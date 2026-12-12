# SeatHold

Flash-sale seat reservations on DynamoDB where the database condition is the lock: five minute holds, automatic release, and no seat sold twice.

[![CI](https://github.com/IMRAN104/seathold/actions/workflows/ci.yml/badge.svg)](https://github.com/IMRAN104/seathold/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

## The problem

Ticketing, clinic appointment slots and limited stock drops all break the same two ways.

The first is the double sale. Two buyers load the page, both see seat C-14 as available, both click, and a typical handler reads the row, checks `status == available`, then writes `status = held`. Both reads happen before either write, so both buyers get the seat. One of them finds out at the door.

The second is the stuck cart. A buyer holds four seats and closes the tab. If the release depends on a cleanup job, a timer in some process, or the buyer coming back, those seats can stay locked for the whole sale while real buyers are told it is sold out.

I built a reservation system where the database write itself decides who wins, and an abandoned hold stops counting the instant it lapses. Then I load tested it: 1000 concurrent buyers against 100 seats gave exactly 100 holds, zero seats held by two buyers, and the abandoned holds went back on sale and were bought by a second wave.

## How it works

```mermaid
sequenceDiagram
    participant A as Buyer A
    participant B as Buyer B
    participant API as SeatHold API
    participant DB as DynamoDB

    A->>API: POST /events/gig/holds {seats: [C-14]}
    B->>API: POST /events/gig/holds {seats: [C-14]}
    API->>DB: UpdateItem C-14 IF status = AVAILABLE OR holdExpiresAt < now
    API->>DB: UpdateItem C-14 IF status = AVAILABLE OR holdExpiresAt < now
    DB-->>API: ok (A's write lands first)
    DB-->>API: ConditionalCheckFailedException (B)
    API-->>A: 201 hold, expires in 5 min
    API-->>B: 409 seats_taken
    A->>API: POST /holds/{id}/confirm, Idempotency-Key: pay-81
    API->>DB: TransactWriteItems: seat to SOLD, hold to CONFIRMED, put ORDER#pay-81
    DB-->>API: ok
    API-->>A: 200 order
```

1. **Hold.** A hold is a conditional `UpdateItem` on the seat row: set `status = HELD`, `holdId`, `holdExpiresAt`, only if the seat is `AVAILABLE` or its current hold has already lapsed. DynamoDB evaluates the condition and applies the write as one step per item, so of any number of concurrent requests for a seat exactly one succeeds. The others get `ConditionalCheckFailedException`, which the store turns into a plain `SeatsTaken` result. Losing the race is a normal answer, not an error.
2. **Multi-seat hold.** Several seats go into one `TransactWriteItems` with the same condition on each seat plus the hold row. If any seat is taken the whole transaction is cancelled and nothing is written, not even a version bump on the free seats.
3. **Expiry is lazy.** Nothing has to run when a hold lapses. The next buyer's condition `holdExpiresAt < :now` is true, so their write wins. The seat map also reports lapsed holds as available.
4. **Confirm.** `TransactWriteItems` flips every seat to `SOLD` (only if it still carries this hold id and the hold has not lapsed), marks the hold row `CONFIRMED`, and puts an order row keyed by the client's idempotency key with `attribute_not_exists`. All of it lands or none of it does.
5. **Retried confirm.** A payment provider that calls back twice with the same key gets the same order back: the order row already exists, so the store returns it and writes nothing. A key reused for a different hold is refused.
6. **Release.** `DELETE /holds/{id}` is one `TransactWriteItems`: delete the hold row on the condition that it is still `ACTIVE`, and free each seat that still carries this hold id. Seats that lapsed and went to someone else are left out of the transaction. If it cannot commit, nothing changes and the release can be retried. Confirm has the same `ACTIVE` condition on the same row, so a release and a confirm racing each other cannot both win. A contract test races the two on the same hold.
7. **Sweeper and TTL.** A background sweeper writes lapsed holds back to `AVAILABLE`, and DynamoDB TTL deletes old hold rows. Both are housekeeping only. DynamoDB TTL deletes can lag by up to about 48 hours, so correctness never depends on them: the expiry check lives in the condition expressions.

### Key design

One table, three kinds of item:

| PK | SK | Attributes |
|---|---|---|
| `EVENT#<eventId>` | `SEAT#<row>-<number>` | `status`, `holdId`, `holdExpiresAt` (epoch ms), `version` |
| `HOLD#<holdId>` | `HOLD` | `eventId`, `seats`, `expiresAt`, `state`, `idempotencyKey` (set on confirm), `ttl` |
| `ORDER#<idempotencyKey>` | `ORDER` | `orderId`, `holdId`, `eventId`, `seats`, `confirmedAt` |

All seats of an event share a partition key, so the seat map is one logical `Query` (paginated) with `begins_with(SK, "SEAT#")`. Hold and order rows get their own partitions because they are looked up by id from `POST /holds/{id}/confirm`, which carries no event id. `version` goes up by one on every seat write and makes it easy to see in tests that a rolled-back hold touched nothing.

**Hot partition note.** One very popular event puts every seat write on one partition key. A single DynamoDB partition handles about 1000 write units per second, and DynamoDB's adaptive capacity can split a hot partition by sort key range, which I have not measured. If one event needed more than that, I would shard the partition key by section (`EVENT#<id>#SEC#<n>`) so a hall's writes spread over several partitions, and do the seat map as one query per section.

## Quickstart

You need the .NET 10 SDK. Nothing here needs Docker or an AWS account.

```bash
dotnet build
dotnet test
```

The test project is an xUnit v3 executable, so `dotnet run --project tests/SeatHold.Tests` runs the same suite if `dotnet test` gives you trouble.

Run the API with the in-memory store (the default) and try it:

```bash
dotnet run --project src/SeatHold.Api          # listens on http://localhost:5080

curl -X PUT localhost:5080/events/gig -H 'content-type: application/json' \
     -d '{"rows":2,"seatsPerRow":4}'
curl -X POST localhost:5080/events/gig/holds -H 'content-type: application/json' \
     -d '{"seats":["A-1","A-2"]}'
curl -X POST localhost:5080/holds/<holdId>/confirm -H 'Idempotency-Key: pay-7781'
curl localhost:5080/events/gig/seats
```

Run the load demo in process, against the API, or both:

```bash
dotnet run --project src/SeatHold.LoadDemo                                   # in-memory store, fake clock
dotnet run --project src/SeatHold.LoadDemo -- --api http://localhost:5080    # over HTTP
```

Over HTTP the demo waits out the real hold time before its second wave, so start the API with short holds for that: `SeatHold__HoldSeconds=10 dotnet run --project src/SeatHold.Api`. Other demo options: `--buyers`, `--late-buyers`, `--rows`, `--per-row`, `--seed`.

### With DynamoDB Local

If you have Docker:

```bash
docker compose up --build
dotnet run --project src/SeatHold.LoadDemo -- --api http://localhost:8080
```

Compose starts DynamoDB Local and the API with `SeatHold__Store=DynamoDb`, 45 second holds, a 5 second sweep interval and table creation on startup. Both ports are published on 127.0.0.1 only, since the API has no authentication. The API waits up to a minute for DynamoDB Local to accept connections before creating the table, so the slower JVM start is not a problem. I have not run compose end to end yet. The numbers below come from running the DynamoDB Local jar on port 8000 by hand with the API using the default 30 second sweep interval:

```bash
SeatHold__Store=DynamoDb \
SeatHold__HoldSeconds=45 \
SeatHold__DynamoDb__ServiceUrl=http://localhost:8000 \
SeatHold__DynamoDb__CreateTable=true \
dotnet run --project src/SeatHold.Api
```

The contract tests also run against DynamoDB Local when you point them at it. Without the variable they skip.

```bash
SEATHOLD_DYNAMODB_URL=http://localhost:8000 dotnet test
```

Other settings: `SeatHold__SweepSeconds` (default 30), `SeatHold__MaxSeatsPerHold` (default 10, at most 98), `SeatHold__DynamoDb__TableName` (default `seathold`), and `SeatHold__DynamoDb__Region` (default `us-east-1`). The API refuses to start on a hold or sweep time below one second.

## API

| Call | Result |
|---|---|
| `GET /` | `200` plain-text health check. |
| `PUT /events/{id}` `{"rows":10,"seatsPerRow":10}` | Creates seats A-1 to J-10. Idempotent. `400 bad_layout` outside 1 to 52 rows or 1 to 200 seats per row. |
| `POST /events/{id}/holds` `{"seats":["A-1","A-2"]}` | `201` hold with `expiresAt`. `409 seats_taken` with the seats that were taken. `404 unknown_seats`. `400 bad_seats` for empty, duplicate, malformed or more than `MaxSeatsPerHold` (default 10) seats. |
| `POST /holds/{id}/confirm` with `Idempotency-Key` header | `200` order. A replay returns the same order with `Idempotent-Replayed: true`. `410 hold_expired`, `404 hold_not_found`, `409 key_reused` or `already_confirmed`, `400 missing_idempotency_key` without a valid key. |
| `DELETE /holds/{id}` | `204`, `404 hold_not_found`, or `409 already_sold`. |
| `GET /events/{id}/seats` | Counts and every seat with its status as of now. `404 event_not_found`. |

Event-id calls require 1 to 64 characters of letters, digits, dash and underscore, and answer `400 bad_event_id` otherwise. Malformed or empty JSON bodies return `400 bad_request`, and unexpected server failures return `500 internal_error`. If the store keeps hitting other in-flight transactions on the same items and gives up, a hold answers `409 seats_taken` naming the contended seats, because a seat inside another buyer's write is not free for this one. Confirm and release answer `503 busy` with `Retry-After: 1` instead; nothing was written, so retrying is safe.

## Demo walkthrough

The demo seeds 100 seats (10 rows of 10) and runs three acts:

1. 1000 buyers are started, wait at one gate, and are released together. Each goes for a random seat; on `seat taken` they read the seat map, pick a random free seat and try again, until the map shows nothing left.
2. Of the 100 winners, 60 pay (and each of them fires the payment callback twice, in parallel, with the same idempotency key), 10 cancel, and 30 walk away.
3. The demo waits until the abandoned holds have lapsed, checks they show as free (in process, before any sweep has run), then lets 300 late buyers fight over what is left and confirms them.

It checks the invariants at each step and exits non-zero if any fail. This is the in-process run, on a 4 core Linux VM:

```
Wave 1: 1000 buyers, 100 won a seat, 900 went home empty
  1036 hold attempts, 936 lost the race (seat taken), 936 seat map reads
  598 ms, 3299 calls/s (hold attempts plus map reads)
  [ok] 100 holds won for 100 seats
  [ok] 0 seats held by two buyers
  [ok] every seat shows as held after wave 1
60 buyers paid (each callback sent twice, in parallel), 10 cancelled, 30 walked away
  [ok] 0 paying buyers had a callback refused
  [ok] 0 retried callbacks produced a different order

  A  # # h # h h # h . #
  B  . h h # # # h . h h
  C  # # # # . # # # # #
  ...
     free 10, held 30, sold 60   (. free, h held, # sold)

Holds expired. Before any sweep the map shows 40 seats available (10 cancelled + 30 abandoned)
  [ok] abandoned seats are back in the pool
Sweeper wrote 30 lapsed seats back to available

Wave 2: 300 buyers, 40 won a seat, 260 went home empty
  310 hold attempts, 270 lost the race (seat taken), 270 seat map reads
  107 ms, 5401 calls/s (hold attempts plus map reads)
  ...
  [ok] 100 of 100 seats sold
  [ok] 100 distinct orders for 100 seats

Result: 100 seats sold to 100 orders, 1206 'seat taken' answers handled as normal outcomes, all invariants held
```

The same demo, same machine, over HTTP:

| Setup | Wave 1 (1000 buyers) | Lost races, both waves | Seats sold | Orders | Invariants |
|---|---|---|---|---|---|
| In process, in-memory store | 598 ms | 1206 | 100 | 100 | all held |
| API, in-memory store, 10 s holds | 1942 ms, 979 calls/s | 1161 | 100 | 100 | all held |
| API, DynamoDB Local, 45 s holds | 11591 ms, 164 calls/s | 1183 | 100 | 100 | all held |

A "call" is one hold attempt or one seat map read; each lost race costs one of each.

In the DynamoDB Local run the API's sweeper never logged a reset. Wave 2 buyers claimed all 30 lapsed seats straight through the expiry condition before a sweep got to them, which is the lazy expiry doing its job.

The DynamoDB Local throughput says nothing about real DynamoDB. DynamoDB Local is a Java process on SQLite on the same 4 cores as the API, the demo and its 1000 buyers.

### Tests

The test suite has 211 cases (counted as individual cases reported by `dotnet test`, with each `[Theory]` row counted separately): the 43-case store contract runs once against the in-memory store and once against DynamoDB Local, plus 2 DynamoDB-only conflict cases, 31 API cases, 29 seat id cases, 18 store setup cases, 37 in-process DynamoDB unit cases (cancellation, internal guards, and table setup), 7 core model cases, and 1 sweeper case. Without `SEATHOLD_DYNAMODB_URL`, `dotnet test` reports 166 passed and 45 skipped. With DynamoDB Local configured, all 211 cases run; an earlier full run of the original 98-case suite on a 4-core VM took 2 minutes 53 seconds, almost all of it in the DynamoDB concurrency cases.

The headline case starts 500 buyers, parks them all on one gate, then opens it. Each walks the 50 seats in its own random order until it lands one. The test asserts exactly 50 winners, 450 losers, 50 distinct seats and a seat map where every seat carries its winner's hold id. It runs with three seeds. Other cases: 500 buyers on one seat, 300 overlapping pair and triple holds, 100 parallel confirms with one key, 20 parallel confirms with different keys, release racing confirm on the same hold, a full sale under load, a clock that starts half a millisecond into a tick, expiry at and just past the boundary, a late confirm after someone else claimed the seat, release of a lapsed hold, multi-seat rollback, and abandoned holds returning to the pool.

Every expiry test moves a `FakeTimeProvider` instead of sleeping. `TimeProvider` is injected into both stores and the API.

I ran the nine in-memory concurrency cases 25 times in a row: 225 executions, no failures. After the fixes below I ran the DynamoDB Local suite five more times, all green.

Running the contract against DynamoDB Local found three real problems that the in-memory store could not:

- A parallel retry could commit between my read of the order row and my read of the hold row, so a duplicate callback was told `already_confirmed` instead of getting its order. The store now checks the key on a confirmed hold row and returns the order.
- DynamoDB Local answers heavy transaction contention with a 500 ("timed out waiting for a lock") that real DynamoDB would not send. The SDK retries those, so transactions now carry a client request token and the single-seat hold treats "condition failed, but the seat holds my own hold id" as a win. The client for DynamoDB Local also gets 10 SDK retries instead of the default 3; the API and the tests build it with the same code.
- DynamoDB Local really runs TTL deletes. My test clock started at a fixed date in the past, so hold rows carried a `ttl` in the past and vanished mid-test. The test clock now starts at the real time.

## Design decisions and trade-offs

- **Conditions over locks.** No application lock, no Redis, no "SELECT then UPDATE". Any number of API instances can serve the same event because the only arbiter is the conditional write.
- **Single seat uses UpdateItem, several seats use a transaction.** A transaction costs twice the write units, and a single conditional update is already atomic. The cost is two code paths; the contract tests cover both.
- **The hold row is written after the single-seat update.** If that put fails, the store makes a best-effort attempt to free the seat right away rather than leaving it dead for the hold duration. If that compensation write fails (logged as a warning) or the process dies in between, the seat lapses at expiry like any abandoned hold.
- **Conflict retries.** A write that touches an item inside someone else's in-flight transaction gets `TransactionConflict`. That is bad timing, not a lost race, so the store retries a few times with jitter. A hold that is still conflicting reports the contended seats as taken; a confirm or release first re-reads the rows to report a winner that landed meanwhile, and only then gives up with `503 busy`.
- **Order keyed by idempotency key.** The key the payment provider sends is the order's identity. That makes "same callback twice" a conditional put that fails, not an extra lookup table.
- **The in-memory store enforces the same rules under one lock.** It proves the logic and the invariants and lets the tests and demo run anywhere. DynamoDB Local proves the real conditional writes and transactions. Neither reproduces production throttling, partition limits or multi-AZ latency.
- **Sweeper uses a Scan.** Fine at demo size. With many events I would add a sparse GSI on `holdExpiresAt` and query only held seats.
- **Times are whole milliseconds.** DynamoDB stores epoch milliseconds, so both stores truncate the clock to the millisecond before comparing or returning a time. Otherwise a hold could look expired to confirm and still held to the next buyer for up to a millisecond.
- **Hold size capped at 10 seats.** The confirm transaction uses one item per seat plus the hold row and the order row, and DynamoDB allows 100, so the setting can go up to 98.
- **`PUT /events/{id}`** is a setup endpoint that seeds an event's seating grid. Buyers never call it.

### Deliberately cut

- **Payments.** Confirm stands in for the payment callback. The idempotency key is where a real provider's key would go.
- **Auth.** No users, no tokens. Anyone can confirm any hold id they know.
- **UI.** The seat map print in the demo is the UI.
- **Multi-region.** DynamoDB global tables resolve conflicts with last writer wins, which is the wrong rule for seats. Doing this across regions needs a home region per event, and that is a different project.
- **Waitlist.** Released seats go back to whoever asks next.

## Limitations and risks

- Seat reservation is a well known problem. What this repo adds is the measured load test and the edge cases around expiry, retries and transactions, not a new idea.
- DynamoDB Local does not reproduce throttling, partition limits or the latency of real DynamoDB, so I make no production-scale claims. The numbers above are correctness numbers first; the timings are what one small machine did.
- The hot partition for one big event is described above but not load tested.
- Clocks: `:now` comes from the API server. Several servers with skewed clocks would disagree about when a hold lapsed by the size of the skew. With NTP that is milliseconds against a five minute hold.
- I have not run `docker compose` end to end. The DynamoDB path it sets up is the one I ran by hand.
- The in-memory store keeps expired and confirmed holds (released holds are removed) and every order for the life of the process. DynamoDB TTL deletes unconfirmed hold rows a day after expiry, so a confirm that late gets `hold_not_found` there and `hold_expired` in memory.

## Project layout

```
src/SeatHold.Core        domain types and the ISeatStore contract
src/SeatHold.InMemory    same rules under a lock, for tests and the demo
src/SeatHold.DynamoDb    conditional writes and transactions with AWSSDK.DynamoDBv2
src/SeatHold.Api         minimal API, store picked by configuration
src/SeatHold.LoadDemo    concurrent buyers, seat map print, invariant checks
tests/SeatHold.Tests     xUnit v3: store contract, API, setup, seat ids, DynamoDB unit tests
```

## License

MIT, see [LICENSE](LICENSE).
