# Design Decisions and Trade-offs

This document explains the major architectural choices in SeatHold, the alternatives that were rejected, and the trade-offs the current code accepts.

## Conditional writes instead of distributed locks

- **Decision**: Enforce seat ownership and state transitions directly in DynamoDB `ConditionExpression` checks (`DynamoDbSeatStore.cs`, `DynamoDbSeatStore.Confirm.cs`), with no external lock service.
- **Alternatives rejected**:
  - Application-level read-then-write (`GetItem` -> check status -> `PutItem`): allows double sales under concurrent requests.
  - External distributed lock (Redis Redlock / lease per seat): adds a second stateful dependency, lock-expiry fencing problems (a paused worker can still write after its lease expires), and extra network hops.
- **Trade-off**: Correctness is tied to DynamoDB's single-item atomicity and `TransactWriteItems` isolation. API instances stay completely stateless, at the cost of handling `TransactionConflict` retries when multiple transactions touch overlapping items.

## Lazy expiry in condition expressions

- **Decision**: Treat expiry as a predicate evaluated on every write (`holdExpiresAt < :now` in `ClaimCondition`, `holdExpiresAt >= :now` in `SellCondition`) and projected on reads (`Seat.AsSeenAt(now)`). `ExpiredHoldSweeper` and DynamoDB TTL are housekeeping only.
- **Alternatives rejected**:
  - Sweeper-driven release (seats stay blocked until a background job resets them): stalls inventory whenever the sweeper lags or crashes.
  - DynamoDB TTL as the expiry mechanism: AWS documents TTL deletion lag of up to about 48 hours, which is unusable for 5-minute flash-sale holds.
- **Trade-off**: Every hold and confirm must carry the server's current timestamp `:now` and check `holdExpiresAt` explicitly, and the read path (`GetSeatMapAsync`) must normalize lapsed holds in memory. In exchange, abandoned seats become claimable on the exact millisecond they lapse with zero background dependency.

## Single-seat `UpdateItem` vs. multi-seat transactions

- **Decision**: `TryHoldAsync` branches on `seatIds.Count == 1`. A single seat uses a conditional `UpdateItem` followed by `PutItem` for the hold row (`HoldOneAsync`), whereas 2 or more seats use a single `TransactWriteItems` covering all seats and the hold row (`HoldManyAsync`).
- **Alternatives rejected**:
  - Always using `TransactWriteItems`: simpler (one code path), but DynamoDB transactions cost 2 write capacity units per item instead of 1 and take transaction locks on the items.
  - Using sequential `UpdateItem` calls for multi-seat holds with rollback: leaves partially held seats visible to concurrent buyers and requires complex rollback under crashes.
- **Trade-off**: Two hold code paths to test and maintain, plus a small window on the single-seat path between updating the seat and writing `HOLD#<holdId>`. If `PutItem` fails, `SaveHoldRecordAsync` makes a best-effort compensation call to `FreeSeatAsync` with `CancellationToken.None` (logging a warning if compensation also fails) and rethrows the original error; if the process dies in between, the seat cannot be confirmed and lapses automatically at `holdExpiresAt`. Both paths are covered by the shared `SeatStoreContract` suite.

## Idempotency key as the order partition key

- **Decision**: Store orders at `PK = ORDER#<idempotencyKey>`, `SK = ORDER`, written inside `SellTransaction` with `ConditionExpression = "attribute_not_exists(PK)"`. Also write `idempotencyKey` onto the confirmed `HOLD#<holdId>` row and remove its `ttl`.
- **Alternatives rejected**:
  - Keying orders by random `orderId` plus a GSI on `idempotencyKey`: DynamoDB GSIs are eventually consistent and cannot enforce uniqueness inside a transaction.
  - Storing a separate deduplication table: adds operational surface without removing the need for a transactional conditional put.
- **Trade-off**: Idempotency keys must be unique across all holds (reusing a key on a second hold returns `409 key_reused`), and keys are bounded to 128 characters (`HoldRequestRules.MaxIdempotencyKeyLength`) to stay safely within DynamoDB's key size limit. Keeping `idempotencyKey` on the confirmed hold row also closes a real race found against DynamoDB Local: if a parallel retry commits between reading `ORDER#<key>` and reading `HOLD#<holdId>`, the store checks `hold.IdempotencyKey == idempotencyKey` and re-reads the order instead of wrongly returning `already_confirmed`.

## Single-transaction release with seat-shrinking retries

- **Decision**: `ReleaseAsync` deletes `HOLD#<holdId>` (conditioned on `#state = :active`) and frees its seats (conditioned on `holdId = :hold AND #status = :held`) in one `TransactWriteItems`. If a seat condition fails because the hold lapsed and another buyer or the sweeper moved that seat, `ReleaseAsync` drops those seat ids from its local list and retries with a fresh `ClientRequestToken`.
- **Alternatives rejected**:
  - Deleting the hold row first, then freeing seats one by one: if the process fails midway, the hold row is gone so the caller cannot retry, leaving seats stuck until expiry.
  - Freeing seats first, then deleting the hold row: a concurrent `ConfirmAsync` could observe an active hold while seats are being freed, or fail partially.
- **Trade-off**: Release uses a transaction (2 WCU per item) and can take multiple attempts if seats are being claimed concurrently after expiry. In return, `ReleaseAsync` and `ConfirmAsync` both gate on `#state = :active` on `HOLD#<holdId>`, making them mutually exclusive, and an interrupted release leaves the hold row intact so retrying is safe.

## Whole-millisecond clock truncation

- **Decision**: Both stores read time through `StoreTime.Now(clock)`, which truncates `DateTimeOffset` to whole Unix milliseconds (`StoreTime.cs`), and evaluate expiry as `now <= expiresAt` (live) vs. `expiresAt < now` (expired).
- **Alternatives rejected**:
  - Comparing raw `DateTimeOffset` (100 ns ticks) in memory while storing Unix milliseconds in DynamoDB: creates up to a 1 ms dead zone where an in-memory check considers a hold expired while DynamoDB's truncated `holdExpiresAt` still considers it live.
- **Trade-off**: Sub-millisecond clock precision is discarded by design. Both stores behave identically at expiry boundaries, verified by the sub-millisecond contract tests in `SeatStoreContract.Expiry.cs`.

## Single-table layout and key prefixes

- **Decision**: Keep seats (`EVENT#<eventId>` / `SEAT#<seatId>`), holds (`HOLD#<holdId>` / `HOLD`), and orders (`ORDER#<idempotencyKey>` / `ORDER`) in one DynamoDB table.
- **Alternatives rejected**:
  - Three separate tables: requires managing three tables and three TTL/billing configs without providing stronger transactional guarantees (`TransactWriteItems` works across tables in the same region, so table count does not change transaction semantics).
  - Putting holds under `PK = EVENT#<eventId>`: would force `POST /holds/{id}/confirm` and `DELETE /holds/{id}` to require an `eventId` in the URL or require a GSI to look up a hold by id.
- **Trade-off**: Reading an event's seat map is a single logical `Query` (`begins_with(SK, "SEAT#")`), and hold/order lookups are direct `GetItem` calls by id. The downside is that all seat writes for one event hit one partition key (discussed in [limitations.md](limitations.md)).

## Cap on seats per hold (default 10, maximum 98)

- **Decision**: Default `MaxSeatsPerHold` to 10 (typical flash-sale checkout cap) and enforce a hard ceiling of `SeatHoldOptions.MaxSeatsLimit = 98` in both store constructors and API startup (`StoreSetup.Check`).
- **Alternatives rejected**:
  - Allowing unbounded holds split across multiple transactions: loses all-or-nothing atomicity on hold and confirm.
- **Trade-off**: A single hold can never exceed 98 seats because `SellTransaction` writes `N` seat updates + 1 hold update + 1 order put, and DynamoDB caps `TransactWriteItems` at 100 items.

## Separate conflict retry policies for holds vs. confirm and release

- **Decision**:
  - `TryHoldAsync` retries `TransactionConflict` up to 6 times (`Conflicts.cs`) with linear jitter (`5..19 ms * attempt`), then returns `409 seats_taken` naming only the contended seats.
  - `ConfirmAsync` and `ReleaseAsync` retry up to `WriteAttempts = 12` times, perform one final read pass to surface a concurrent winner (replay, `AlreadySold`, `HoldNotFound`), and throw `SeatStoreBusyException` -> HTTP `503 busy` with `Retry-After: 1` only if still unresolved.
- **Alternatives rejected**:
  - Returning `503` on hold conflicts: from a buyer's perspective, a seat currently locked inside another buyer's transaction is unavailable, and the client already knows how to handle `409 seats_taken`.
  - Returning `409` on unresolved confirm conflicts: would mislead a payment webhook into thinking the payment permanently failed when nothing was written and a retry is safe.
- **Trade-off**: Holds fail fast into normal buyer retry flows, while confirms tolerate bursts of parallel webhook retries (tested with 100 parallel confirms in `SeatStoreContract.Concurrency.cs`) and clearly signal safe retryability with `503` if contention persists.

## Shared contract suite, in-memory store, and injected `TimeProvider`

- **Decision**: Put all domain rules behind `ISeatStore`, implement `InMemorySeatStore` under one `lock (_gate)`, inject `TimeProvider` into both stores, `ExpiredHoldSweeper`, and `TableSetup`, and run the same 43-case `SeatStoreContract` suite against both `InMemorySeatStore` and `DynamoDbSeatStore`.
- **Alternatives rejected**:
  - Testing only against DynamoDB Local: slows local iteration and blocks developers without Java or Docker.
  - Using `Task.Delay` in expiry tests: makes tests slow and timing-flaky.
- **Trade-off**: Maintaining two store implementations requires keeping edge-case behavior aligned (such as validation order, options snapshotting, and mixed taken/unknown seat precedence). In return, the 166 non-DynamoDB-Local cases run with zero external services (about 30 seconds in the last run, on a shared VM), and `FakeTimeProvider` tests exact millisecond expiry boundaries deterministically.

## Startup table bootstrap in `IHostedLifecycleService.StartingAsync`

- **Decision**: When `SeatHold:DynamoDb:CreateTable = true`, run `TableSetup.EnsureTableAsync` inside `StorePreparationService.StartingAsync` (`StoreSetup.cs`), waiting up to 60 seconds (500 ms poll) for DynamoDB Local to accept connections and become `ACTIVE`, then enabling TTL.
- **Alternatives rejected**:
  - Blocking synchronously before `app.Run()`: ignores host `SIGTERM`/`SIGINT` cancellation while waiting for DynamoDB Local to boot.
  - Creating the table lazily on the first HTTP request: exposes startup latency and failure modes to callers and races with `ExpiredHoldSweeper`.
- **Trade-off**: Only intended for local runs (`CreateTable` defaults to `false`). In a real AWS deployment, table provisioning and IAM permissions belong in infrastructure code.
