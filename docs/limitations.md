# Limitations and Scope

SeatHold is a focused portfolio project demonstrating conditional-write concurrency control, lazy hold expiry, and idempotent confirmation. This document records its real limits, scaling bottlenecks, security boundaries, and unverified areas.

## What this project is not

- **Not a payment integration**: `POST /holds/{id}/confirm` stands in for a payment callback. There is no payment intent creation, webhook signature verification, refund flow, or ledger reconciliation.
- **Not authenticated or multi-tenant**: There are no user accounts, sessions, JWTs, API keys, or authorization checks. Any caller who knows a `holdId` can confirm or release it, and any caller can seed seats via `PUT /events/{id}`.
- **Not a frontend or full ticketing system**: There is no web UI (the console seat map in `SeatHold.LoadDemo` is the only visual), no pricing tiers, no seat-type metadata, no waitlist/virtual queue, and no ticket transfer or cancellation after sale.
- **Not multi-region active-active**: DynamoDB global tables replicate asynchronously with last-writer-wins conflict resolution, which can allow two regions to claim the same seat simultaneously. Multi-region support would require pinning each event to a single home region and routing writes there.

## Scaling and performance limits

- **Single hot partition per event**: Every seat for an event shares `PK = EVENT#<eventId>`. A single DynamoDB partition supports roughly 1000 write capacity units per second (500 transactional writes per second, since transactions consume 2 WCU per item). Adaptive capacity can split hot partitions by sort key range, but that behavior has not been measured here. For a very large flash sale, the partition key would need to be sharded by section (for example `EVENT#<id>#SEC#<n>`), with `GetSeatMapAsync` fanning out one query per section.
- **Full-table `Scan` in the sweeper**: `DynamoDbSeatStore.SweepExpiredHoldsAsync` runs a strongly consistent paginated `Scan` across the entire table, then issues one conditional `UpdateItem` per expired seat. That is fine at demo size, but expensive on a large table with many historical events and orders. Production scale would need a sparse GSI populated only on currently held seats (for example keyed by bucket + `holdExpiresAt`) so sweeps query only active holds.
- **Full seat-map read and in-memory sort**: `GetSeatMapAsync` queries every seat of an event with `ConsistentRead = true` and sorts them in memory using `SeatIds.Order`. There is no caching, pagination at the HTTP layer, or section filtering.
- **Seed throughput and HTTP cap**: `CreateSeatsAsync` uses parallel conditional `PutItem` calls (`MaxDegreeOfParallelism = 16`) instead of `BatchWriteItem` so reseeding never overwrites held or sold seats. The HTTP endpoint `PUT /events/{id}` caps each request at 52 rows by 200 seats per row (10,400 seats), even though `SeatIds` itself supports up to 702 rows (`A`..`ZZ`) by 999 seats.
- **Hold size hard limit**: `MaxSeatsPerHold` defaults to 10 and cannot exceed 98 (`SeatHoldOptions.MaxSeatsLimit`) because DynamoDB caps `TransactWriteItems` at 100 items and confirmation writes `N` seats + 1 hold + 1 order.

## Correctness edge cases and clock assumptions

- **Server-side clock skew**: `:now` is read from each API server's `TimeProvider` (`DateTimeOffset.UtcNow`), not a central database clock. Across multiple API instances, clock skew means servers can disagree on whether a hold has lapsed by the magnitude of the skew. Standard NTP keeps skew to milliseconds relative to a 5-minute hold, but severe clock drift on one instance could cause premature expiry or slightly late acceptance.
- **Single-seat hold partial failure window**: In `HoldOneAsync`, the seat `UpdateItem` runs before the `PutItem` for `HOLD#<holdId>`. If `PutItem` fails, `SaveHoldRecordAsync` attempts a best-effort `FreeSeatAsync` with `CancellationToken.None` and logs a warning if compensation also fails. If the process crashes between the two writes (or compensation fails), that seat remains `HELD` with no hold row, cannot be confirmed or explicitly released, and stays locked until `holdExpiresAt` lapses.
- **Release seat-shrinking loop bound**: `ReleaseAsync` uses `WriteAttempts = 12` as the combined iteration limit for both `TransactionConflict` retries and seat-shrinking retries when a lapsed hold's seats are being claimed one by one. Under pathological concurrent claiming across more than 12 rounds, release could surface `503 busy` and require a client retry.

## Behavioral differences between stores

| Area | `InMemorySeatStore` | `DynamoDbSeatStore` |
|---|---|---|
| Durability | Process memory only; all state is lost on restart. | Persisted in DynamoDB (or in-memory SQLite when DynamoDB Local runs with `-inMemory`). |
| Memory / storage retention | Keeps expired and confirmed holds and all orders for the life of the process (released holds are removed). No eviction. | Active holds carry a `ttl` of `expiresAt + 24h` (removed on confirm). Orders and confirmed holds are retained indefinitely. |
| Very late confirm (> 24h after expiry) | Always returns `410 hold_expired`. | Returns `410 hold_expired` while the hold row remains, then `404 hold_not_found` after DynamoDB TTL deletes the row (deletion can lag up to ~48h past `ttl`). |
| Hold id length guard | Any unknown string misses `_holds` and returns `HoldNotFound`. | Rejects empty or >128-character hold ids before calling `GetItem` so callers cannot trigger DynamoDB's 2048-byte partition key error. |
| Concurrency mechanism | Single `lock (_gate)` per store instance; no `TransactionConflict` or `SeatStoreBusyException`. | Conditional writes and `TransactWriteItems`; retries conflicts and throws `SeatStoreBusyException` if confirm/release remains contended. |

## Security scope

- **No auth or access control**: Do not expose `SeatHold.Api` directly to untrusted networks without placing an authenticated gateway or adding auth middleware. `docker-compose.yml` binds both `8000` and `8080` to `127.0.0.1` for this reason.
- **No rate limiting or request throttling**: A flood of hold or seat-map requests hits the store directly.
- **No TLS in the container**: `src/SeatHold.Api/Dockerfile` listens on plain HTTP (`http://+:8080`).
- **Local client credentials**: Setting `SeatHold:DynamoDb:ServiceUrl` switches `StoreSetup` to `LocalClient`, which uses hardcoded dummy credentials (`"local"`, `"local"`) and `MaxErrorRetry = 10` for DynamoDB Local. Leave `ServiceUrl` empty to use the standard AWS SDK credential and endpoint chain.
- **Input bounds enforced**: Event ids (`^[A-Za-z0-9_-]{1,64}$`), seat ids (`^[A-Z]{1,2}-[1-9][0-9]{0,2}$`), hold ids (`1..128` chars), idempotency keys (`1..128` non-whitespace chars), layout bounds (`1..52` rows, `1..200` seats/row), and hold size (`1..MaxSeatsPerHold`).

## Unverified and environment-blocked items

- **Real AWS DynamoDB**: All DynamoDB tests and demo runs target DynamoDB Local (Java + SQLite) or in-process `StubDynamoClient` unit tests. Real AWS DynamoDB throttling, partition splits, multi-AZ network latency, and IAM credential resolution have not been tested.
- **Docker Compose end-to-end**: `docker-compose.yml` and `src/SeatHold.Api/Dockerfile` have not been run end to end; DynamoDB Local verification was done by running the DynamoDB Local JAR directly against `SeatHold.Api` (and CI runs DynamoDB Local as a GitHub Actions service container).
- **DynamoDB Local contract tests without `SEATHOLD_DYNAMODB_URL`**: Running `dotnet test` locally without setting `SEATHOLD_DYNAMODB_URL` skips the 45 cases in `DynamoDbSeatStoreTests` (166 of 211 cases execute).
- **`SeatHold.LoadDemo` unit tests**: The load demo has no dedicated xUnit test project coverage; its CLI and end-to-end invariant checks are verified by running it directly (including default and small-crowd runs in `.github/workflows/ci.yml`).
