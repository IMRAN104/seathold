# SeatHold Documentation

This folder documents the architecture, design trade-offs, operational limits, and technical interview talking points for SeatHold. For the project overview, quickstart commands, API summary, and measured demo runs, see the root [README.md](../README.md).

## Guides

| Document | Contents |
|---|---|
| [architecture.md](architecture.md) | Solution layout, DynamoDB single-table schema, seat and hold state machines, conditional write and transaction flows, retry rules, and startup lifecycle. |
| [decisions.md](decisions.md) | Key design choices, alternatives considered and rejected, and the concrete trade-offs in the current code. |
| [limitations.md](limitations.md) | Known scaling bottlenecks, clock and storage edge cases, security boundaries, unverified paths, and features intentionally excluded. |
| [interview-guide.md](interview-guide.md) | Likely system design and implementation questions with concise answers grounded in the codebase, plus follow-up probes. |

## Quick lookup

- Single-table keys, attributes, and condition expressions: [architecture.md](architecture.md#dynamodb-single-table-schema)
- Seat and hold state transitions: [architecture.md](architecture.md#state-machines)
- Confirm idempotency and release vs. confirm race handling: [architecture.md](architecture.md#confirm-and-release-algorithms)
- Why single-seat holds use `UpdateItem` while multi-seat holds use `TransactWriteItems`: [decisions.md](decisions.md#single-seat-updateitem-vs-multi-seat-transactions)
- Why expiry is lazy rather than driven by DynamoDB TTL or a sweeper: [decisions.md](decisions.md#lazy-expiry-in-condition-expressions)
- Hot partition limits, clock skew, and missing production features: [limitations.md](limitations.md)
