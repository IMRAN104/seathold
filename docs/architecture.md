# Architecture

SeatHold is a .NET 10 seat reservation service designed around storage-enforced concurrency control. Application instances keep no shared lock state; every claim, confirmation, and release is decided inside a conditional write or transaction (or an equivalent single-process lock in the in-memory store).

## Solution layout and dependencies

```mermaid
flowchart LR
    API["SeatHold.Api"] --> Core["SeatHold.Core"]
    API --> InMem["SeatHold.InMemory"]
    API --> Ddb["SeatHold.DynamoDb"]
    InMem --> Core
    Ddb --> Core
    Demo["SeatHold.LoadDemo"] --> Core
    Demo --> InMem
    Tests["SeatHold.Tests"] --> API
    Tests --> Core
    Tests --> InMem
    Tests --> Ddb
```

| Project | Responsibility | External dependencies |
|---|---|---|
| `SeatHold.Core` | Domain records (`Seat`, `Hold`, `Order`), outcome enums, `ISeatStore`, `SeatHoldOptions`, `SeatIds`, `HoldRequestRules`, `StoreTime`, `SeatStoreBusyException`. | None |
| `SeatHold.InMemory` | `InMemorySeatStore`, enforcing the same rules under one `lock (_gate)` for local runs, tests, and in-process demos. | None |
| `SeatHold.DynamoDb` | `DynamoDbSeatStore`, `Items` schema mapping, `Conflicts` retry helper, and `TableSetup` table/TTL bootstrap. | `AWSSDK.DynamoDBv2`, `Microsoft.Extensions.Logging.Abstractions` |
| `SeatHold.Api` | ASP.NET Core minimal API, JSON/HTTP error mapping, configuration validation, `StorePreparationService`, and `ExpiredHoldSweeper`. | ASP.NET Core |
| `SeatHold.LoadDemo` | Concurrent buyer simulator with `InProcessBoxOffice` (using `DemoClock`) and `HttpBoxOffice` (`SocketsHttpHandler`, `MaxConnectionsPerServer = 2048`). | None beyond project refs |
| `SeatHold.Tests` | xUnit v3 suite on Microsoft.Testing.Platform: store contract tests, API tests, setup/config tests, and DynamoDB unit/stub tests. | `xunit.v3`, `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.Extensions.TimeProvider.Testing`, `Microsoft.Testing.Extensions.CodeCoverage` |

## DynamoDB single-table schema

All state lives in one table (`PK` string hash key, `SK` string range key, `PAY_PER_REQUEST` billing when created by `TableSetup`, TTL enabled on attribute `ttl`). Mapping and validation live in `src/SeatHold.DynamoDb/Items.cs`.

| Entity | `PK` | `SK` | Attributes |
|---|---|---|---|
| Seat | `EVENT#<eventId>` | `SEAT#<seatId>` | `status` (`AVAILABLE`, `HELD`, `SOLD`), `holdId` (set when held, kept when sold, removed when freed), `holdExpiresAt` (epoch ms, set when held, removed when sold or freed), `version` (starts at `0`, incremented on every seat write) |
| Hold | `HOLD#<holdId>` | `HOLD` | `eventId`, `seats` (string list), `expiresAt` (epoch ms), `state` (`ACTIVE`, `CONFIRMED`), `idempotencyKey` (added on confirm), `ttl` (epoch seconds = `expiresAt + 24h`, removed on confirm) |
| Order | `ORDER#<idempotencyKey>` | `ORDER` | `orderId`, `holdId`, `eventId`, `seats` (string list), `confirmedAt` (epoch ms) |

Access patterns:
- Seat map (`GetSeatMapAsync`): strongly consistent paginated `Query` on `PK = EVENT#<eventId>` with `begins_with(SK, "SEAT#")`, projected through `Seat.AsSeenAt(now)` and sorted in memory with `SeatIds.Order` (`A-2` before `A-10`, `Z-1` before `AA-1`).
- Hold and order lookups (`ConfirmAsync`, `ReleaseAsync`): strongly consistent `GetItem` by `HOLD#<holdId>` or `ORDER#<idempotencyKey>`. Neither endpoint requires an `eventId`.
- Expired seat cleanup (`SweepExpiredHoldsAsync`): strongly consistent paginated `Scan` with `FilterExpression = "begins_with(SK, :seat) AND #status = :held AND holdExpiresAt < :now"`, followed by conditional `UpdateItem` per matching seat.

## State machines

### Seat lifecycle

```mermaid
stateDiagram-v2
    [*] --> Available: CreateSeatsAsync (version = 0)
    Available --> Held: TryHoldAsync (version + 1)
    Held --> Held: TryHoldAsync when holdExpiresAt < now (new holdId, version + 1)
    Held --> Available: ReleaseAsync with matching holdId (version + 1)
    Held --> Available: SweepExpiredHoldsAsync when holdExpiresAt < now (version + 1)
    Held --> Sold: ConfirmAsync when holdId matches and holdExpiresAt >= now (version + 1)
    Sold --> [*]
```

Key invariants:
- **Expiry boundary**: A hold is live while `now <= expiresAt` and claimable once `expiresAt < now`. `StoreTime.Now(clock)` truncates `TimeProvider.GetUtcNow()` to whole milliseconds so in-memory comparisons and DynamoDB epoch-millisecond attributes use the exact same precision.
- **Lazy read view**: `Seat.AsSeenAt(now)` reports any `Held` seat with `HoldExpiresAt < now` as `Available` with `HoldId = null` and `HoldExpiresAt = null` before any sweep writes to storage.
- **Terminal sold state**: `Sold` seats never satisfy `ClaimCondition`, `FreeSeatAsync`, or `ReleaseTransaction`, and keep `holdId` for sale traceability while dropping `holdExpiresAt`.

### Hold lifecycle

- Created in state `Active` with `ttl = (expiresAt + 1 day)` in epoch seconds.
- Transitions to `Confirmed` atomically during `ConfirmAsync`, recording `idempotencyKey` and removing `ttl` so future confirms with a different key still discover that the hold was already paid for.
- Deleted atomically during `ReleaseAsync` under `#state = :active`.
- If abandoned without release or confirmation, the row remains in storage for the 24-hour grace period until DynamoDB TTL deletes it, so late confirms within that window get `HoldExpired` (`410`) instead of `HoldNotFound` (`404`).

## Request data flows

### Holding seats (`TryHoldAsync`)

1. Validate `eventId` (`^[A-Za-z0-9_-]{1,64}$`) and seat list (1 to `MaxSeatsPerHold`, valid `^[A-Z]{1,2}-[1-9][0-9]{0,2}$`, no duplicates).
2. **Single-seat path** (`HoldOneAsync`):
   - Issues one conditional `UpdateItem` with `ClaimCondition`:
     `attribute_exists(PK) AND (#status = :available OR (#status = :held AND holdExpiresAt < :now))`
     and `ReturnValuesOnConditionCheckFailure = ALL_OLD`.
   - On `ConditionalCheckFailedException`: if the returned `Item` already carries our newly generated `hold.HoldId` (caused by an AWS SDK retry after a dropped response), treat the claim as won and save the hold record; if `Item` is empty, return `UnknownSeats`; otherwise return `SeatsTaken`.
   - Writes `HOLD#<holdId>` with `PutItem`. If `PutItem` fails, makes a best-effort compensation call to `FreeSeatAsync` using `CancellationToken.None` (logging a warning if compensation also fails) and rethrows the original exception.
3. **Multi-seat path** (`HoldManyAsync`):
   - Reads the clock once and builds a single `TransactWriteItems` containing one conditional `Update` per seat plus the `Put` for `HOLD#<holdId>`, using `ClientRequestToken = hold.HoldId`.
   - On `TransactionCanceledException` with `ConditionalCheckFailed`, maps each failed seat index to `missing` (empty `Item`) or `taken` (non-empty `Item`). If any seat is missing, returns `UnknownSeats`; otherwise returns `SeatsTaken` (falling back to all requested seats if cancellation reasons do not name a seat).
4. **Conflict retry** (`Conflicts.RetryAsync`):
   - Retries `TransactionConflictException` and conflict-only `TransactionCanceledException` up to 6 attempts with jittered backoff (`Random.Shared.Next(5, 20) * attempt` ms).
   - If still conflicting after 6 attempts, returns `HoldResult.Taken` naming only the conflicted seats (or all seats if the exception does not name specific items).

### Confirm and release algorithms

Implemented in `src/SeatHold.DynamoDb/DynamoDbSeatStore.Confirm.cs`:

**`ConfirmAsync(holdId, idempotencyKey)`** runs up to `WriteAttempts = 12` transaction attempts:
1. Read `ORDER#<idempotencyKey>` (`ConsistentRead = true`). If found: same `holdId` returns `AlreadyConfirmed` (HTTP `200` with `Idempotent-Replayed: true`); different `holdId` returns `KeyReused` (`409`).
2. Check `HoldRequestRules.IsValidHoldId(holdId)` (non-empty, at most 128 chars) and read `HOLD#<holdId>`. If invalid or missing, return `HoldNotFound` (`404`).
3. If hold state is `Confirmed`: if `hold.IdempotencyKey == idempotencyKey`, re-read `ORDER#<idempotencyKey>` to handle a parallel retry that committed between steps 1 and 2; otherwise return `ConfirmedWithOtherKey` (`409 already_confirmed`).
4. If `hold.IsExpiredAt(now)` or a previous iteration hit a condition failure (`lostCondition`), return `HoldExpired` (`410`).
5. Execute `SellTransaction` (`TransactWriteItems`, `ClientRequestToken = order.OrderId`):
   - Update every seat with `holdId = :hold AND #status = :held AND holdExpiresAt >= :now`, setting `status = SOLD`, removing `holdExpiresAt`, incrementing `version`.
   - Update hold with `#state = :active`, setting `#state = CONFIRMED`, `idempotencyKey = :key`, removing `#ttl`.
   - Put `ORDER#<idempotencyKey>` with `attribute_not_exists(PK)`.
6. On `ConditionalCheckFailed`, set `lostCondition = true` and loop back to step 1 so a parallel confirm or release that won the race is reported accurately rather than masked as expiry.
7. On `TransactionConflict`, back off with jitter and retry (skipping sleep on attempt 12 so one final read pass can observe a winner). If attempt 12 finishes and the final read pass sees no winner, throw `SeatStoreBusyException` (mapped to HTTP `503 busy` with `Retry-After: 1`).

**`ReleaseAsync(holdId)`** enforces mutual exclusion against `ConfirmAsync` on the `HOLD#<holdId>` row:
1. Validate `holdId` and read `HOLD#<holdId>`. Missing returns `HoldNotFound`; `Confirmed` returns `AlreadySold`.
2. Build `ReleaseTransaction` with item 0 as `Delete` on `HOLD#<holdId>` conditioned on `#state = :active`, followed by `Update` on each seat in `seats` conditioned on `holdId = :hold AND #status = :held`. Each attempt gets a fresh `ClientRequestToken` because the seat list can shrink.
3. On `ConditionalCheckFailed`:
   - If index 0 failed, re-read `HOLD#<holdId>` and return `AlreadySold` or `HoldNotFound`.
   - Otherwise remove any seats whose condition failed (they lapsed and were claimed or swept) and retry. If no hold or seat index matched, throw `InvalidDataException` instead of spinning.
4. On `TransactionConflict`, back off and retry up to `WriteAttempts = 12`. After exhausting attempts, re-read `HOLD#<holdId>` once; if still active, throw `SeatStoreBusyException`.

## API pipeline, startup lifecycle, and background work

- **Error handling (`Endpoints.cs`, `Program.cs`)**: `RouteHandlerOptions.ThrowOnBadRequest` is enabled so malformed or empty JSON bodies raise `BadHttpRequestException`, which `UseApiErrorHandler` converts into JSON `ApiError("bad_request", "malformed request")`. Unhandled exceptions log an error and return `500 internal_error`. An endpoint filter catches `SeatStoreBusyException` and sets `Retry-After: 1` with `503 busy`. Client aborts (`OperationCanceledException` when `RequestAborted` is set) are ignored cleanly.
- **Startup table bootstrap (`StoreSetup.cs`)**: When `SeatHold:Store = DynamoDb` and `CreateTable = true`, `StorePreparationService` runs `TableSetup.EnsureTableAsync` inside `IHostedLifecycleService.StartingAsync`. Because `StartingAsync` runs after host lifetime signal handlers register and before Kestrel or `ExpiredHoldSweeper` start, `SIGTERM`/`SIGINT` can cancel startup cleanly while waiting up to 60 seconds (500 ms polling) for DynamoDB Local to accept connections and finish table creation.
- **Background sweeper (`ExpiredHoldSweeper.cs`)**: A `BackgroundService` using `PeriodicTimer` over the injected `TimeProvider` invokes `ISeatStore.SweepExpiredHoldsAsync` every `SweepSeconds` (default 30). Non-cancellation failures are logged as warnings and retried on the next tick.
