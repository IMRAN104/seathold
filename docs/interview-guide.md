# Interview Guide

Concise answers to likely system design and implementation questions about SeatHold, grounded in the current code. Each item notes the relevant files, likely follow-up probes, and honest limits.

## 1. How do you prevent double booking without Redis or an application lock?

**Answer**: The database write itself is the arbiter. In `src/SeatHold.DynamoDb/DynamoDbSeatStore.cs`, claiming a seat uses a conditional write requiring `attribute_exists(PK) AND (#status = :available OR (#status = :held AND holdExpiresAt < :now))`. DynamoDB evaluates the condition and applies the update atomically per item, so of any number of concurrent API instances targeting the same seat, exactly one succeeds and the rest receive `ConditionalCheckFailedException`, which maps to `HoldOutcome.SeatsTaken` (`409`). Multi-seat holds put all seat updates plus the hold `Put` into one `TransactWriteItems` call so the hold succeeds as a whole or writes nothing.

**Follow-up**: *What happens if two buyers request overlapping groups, such as `[A-1, A-2]` and `[A-2, A-3]`?*
DynamoDB serializes conflicting transactions on `A-2`. One commits, and the other either fails its condition on `A-2` (returning `409 seats_taken` with `seats: ["A-2"]` and leaving `A-1` or `A-3` untouched, not even bumping `version`) or hits `TransactionConflict` and retries up to 6 times with jitter (`Conflicts.cs`).

## 2. How does hold expiry work, and why not use DynamoDB TTL or a cron job?

**Answer**: Expiry is lazy and checked inline on every operation:
- Holding checks `holdExpiresAt < :now` (`ClaimCondition`).
- Confirming checks `holdExpiresAt >= :now` (`SellCondition`) and `hold.IsExpiredAt(now)`.
- Reading the seat map projects lapsed holds to `Available` via `Seat.AsSeenAt(now)`.

DynamoDB TTL deletions can lag by up to about 48 hours, and a background job can lag or stop, so neither can enforce a 5-minute hold boundary. `ExpiredHoldSweeper` (default every 30s) and DynamoDB TTL (`expiresAt + 24h` on active holds) are housekeeping only.

**Follow-up**: *Why keep an unconfirmed hold row for 24 hours after expiry?*
So a late confirmation within that window finds the hold row and returns `410 hold_expired` instead of `404 hold_not_found`. Once TTL eventually deletes the row, a confirm returns `404 hold_not_found` (a documented difference from `InMemorySeatStore`, which has no eviction).

## 3. Why does a single-seat hold use `UpdateItem` + `PutItem` instead of `TransactWriteItems`?

**Answer**: DynamoDB transactions cost 2 write capacity units per item instead of 1 and take transaction locks. For one seat (`HoldOneAsync`), a single conditional `UpdateItem` already makes the race atomic at half the write cost, and `PutItem` writes the `HOLD#<holdId>` record right after.

**Follow-up**: *What if `PutItem` fails or the process crashes between the two writes?*
In `SaveHoldRecordAsync`, a failed `PutItem` triggers a best-effort compensation call to `FreeSeatAsync` using `CancellationToken.None` (logging a warning if compensation also fails) and rethrows the original error. If the process crashes in between or compensation fails, no one can confirm that hold, and the seat returns to the pool automatically when `holdExpiresAt` passes.

## 4. How is payment confirmation made idempotent under duplicate webhooks?

**Answer**: Orders are keyed by the caller's `Idempotency-Key` (`PK = ORDER#<idempotencyKey>`, `SK = ORDER`). `SellTransaction` (`DynamoDbSeatStore.Confirm.cs`) atomically updates every seat to `SOLD`, transitions `HOLD#<holdId>` from `ACTIVE` to `CONFIRMED` (storing `idempotencyKey` and removing `#ttl`), and puts the order row with `attribute_not_exists(PK)`. The request also carries `ClientRequestToken = order.OrderId` so AWS SDK retries of the same request are deduplicated by DynamoDB.
- Same hold + same key: returns `200 OK` with the original order and header `Idempotent-Replayed: true`.
- Different hold + same key: returns `409 key_reused`.
- Same hold + different key: returns `409 already_confirmed`.

**Follow-up**: *What race did parallel confirm retries expose against DynamoDB Local?*
If retry A committed between retry B's read of `ORDER#<key>` (not found yet) and retry B's read of `HOLD#<holdId>` (now `CONFIRMED`), retry B originally returned `already_confirmed`. The fix stores `idempotencyKey` on the confirmed hold row; when `ConfirmAsync` sees `HoldState.Confirmed` with a matching `idempotencyKey`, it re-reads `ORDER#<key>` and replays the order.

## 5. How do you handle `DELETE /holds/{id}` racing against `POST /holds/{id}/confirm`?

**Answer**: Both `ReleaseTransaction` and `SellTransaction` gate on `ConditionExpression = "#state = :active"` on the same `HOLD#<holdId>` item. Because DynamoDB transactions serialize conflicting writes on a shared item, they are mutually exclusive:
- If confirm wins, release's index-0 condition fails, `ReleaseAsync` re-reads the hold row, sees `CONFIRMED`, and returns `409 already_sold`.
- If release wins, the hold row is deleted and confirm's re-read returns `404 hold_not_found`.

This race is tested directly in `SeatStoreContract.Concurrency.cs` (`Release_racing_confirm_has_exactly_one_winner`).

**Follow-up**: *What if a buyer releases a lapsed multi-seat hold after another buyer already took one of those seats?*
`ReleaseTransaction` checks `holdId = :hold AND #status = :held` on every seat. If a seat condition fails, `ReleaseAsync` drops those seat ids from its local list and retries with a new `ClientRequestToken`, freeing only the seats that still belong to the old hold and deleting the hold row.

## 6. How do you distinguish a lost race from a transient `TransactionConflict`?

**Answer**: `Conflicts.cs` checks `TransactionConflictException` and `TransactionCanceledException` where no item had `ConditionalCheckFailed` and at least one had `TransactionConflict`.
- **Holds**: retry up to 6 times with jittered backoff (`5..19 ms * attempt`). If still conflicting, return `409 seats_taken` naming only the contended seats, because a seat locked inside another buyer's transaction is not free for this buyer.
- **Confirm and release**: retry up to `WriteAttempts = 12` times, perform one final read pass in case a parallel call succeeded while we were conflicting, and throw `SeatStoreBusyException` only if still unresolved. The API maps that to `503 busy` with `Retry-After: 1`; nothing was written, so retrying is safe.

## 7. Why truncate clocks to whole milliseconds in `StoreTime.cs`?

**Answer**: .NET `DateTimeOffset` has 100-nanosecond ticks, while DynamoDB stores `holdExpiresAt` as Unix epoch milliseconds. Without truncation, a hold expiring at `T + 0.5 ms` would be stored in DynamoDB as `T` ms, creating a 0.5 ms window where in-memory code and DynamoDB disagree on whether the hold has lapsed. `StoreTime.Now(clock)` truncates every read to whole milliseconds so both stores share the exact `now <= expiresAt` boundary, verified by `Sub_millisecond_clock_leaves_no_dead_zone_at_expiry`.

## 8. What real bugs did DynamoDB Local catch that `InMemorySeatStore` did not?

**Answer**: Three concrete issues:
1. The order-read / hold-read race during parallel confirm retries (fixed by storing `idempotencyKey` on the confirmed hold row and re-reading the order).
2. DynamoDB Local returning HTTP 500 lock timeouts under heavy transaction contention, triggering SDK retries (fixed by adding `ClientRequestToken` to transactions, treating own-`holdId` in `ALL_OLD` as a win in `HoldOneAsync`, and raising `MaxErrorRetry` to `10` in `StoreSetup.LocalClient`).
3. DynamoDB Local actively running TTL deletes, which wiped hold rows mid-test when the test clock started at a fixed past date (fixed by initializing `SeatStoreContract.Clock` at current UTC time in whole seconds).

## 9. Where does this break at stadium scale, and how would you evolve it?

**Answer** (see [limitations.md](limitations.md) for details):
1. **Hot partition**: All seats of one event share `PK = EVENT#<eventId>` (~1000 WCU/s per DynamoDB partition; ~500 transactional writes/s). Evolution: shard by section (`EVENT#<id>#SEC#<n>`) and fan out seat-map queries across sections.
2. **Sweeper scan**: `SweepExpiredHoldsAsync` runs a full-table `Scan`. Evolution: add a sparse GSI populated only on `HELD` seats (bucketed key + `holdExpiresAt` sort key) so sweeps query only active holds.
3. **Seat map read load**: `GetSeatMapAsync` runs a strongly consistent query of the whole event on every request. Evolution: put a short-TTL read cache or event-stream projection in front of browsing while keeping hold/confirm writes strongly consistent.
4. **Front-door protection**: Add auth, rate limiting, and a virtual waiting room/queue before popular drops so buyers do not hammer DynamoDB directly.
5. **Multi-region**: Pin each event to a single home region rather than using DynamoDB Global Tables (last-writer-wins breaks seat exclusivity).

## 10. How did you test concurrency, failure paths, and expiry reliably?

**Answer**:
- **Deterministic time**: `TimeProvider` is injected into both stores, `ExpiredHoldSweeper`, and `TableSetup`. Expiry tests advance `FakeTimeProvider` instead of sleeping.
- **Synchronized contention**: `SeatStoreContract.Concurrency.cs` parks all worker tasks on a `TaskCompletionSource` gate (`RaceAsync`, bounded by a 30s timeout) before releasing them together, covering 500 buyers on 50 seats (3 seeds), 500 buyers on 1 seat, 300 overlapping multi-seat holds, 100 parallel confirm retries with one key, 20 confirms with different keys, release vs. confirm races, and a full sale under load.
- **Fault injection without AWS**: `StubDynamoClient` drives 37 unit tests covering malformed cancellation reasons, corrupt DynamoDB items, pagination cursors, single-seat compensation failures, conflict exhaustion, and `TableSetup` retries/timeouts.
- **Honest gap**: Real AWS DynamoDB throttling/latency and `docker compose` end-to-end startup remain unverified locally.
