using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using SeatHold.Core;
using static SeatHold.DynamoDb.Items;

namespace SeatHold.DynamoDb;

public sealed partial class DynamoDbSeatStore
{
    // Payment callbacks for one hold can arrive in a burst, and each of them
    // conflicts with the transaction of the one in front, so allow more tries.
    private const int WriteAttempts = 12;

    public async Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(holdId);
        HoldRequestRules.CheckIdempotencyKey(idempotencyKey);

        var lostCondition = false;
        Exception? lastConflict = null;
        for (var attempt = 1; ; attempt++)
        {
            if (await GetAsync(OrderKey(idempotencyKey), ct) is { } orderItem)
            {
                var existing = ToOrder(orderItem);
                return existing.HoldId == holdId
                    ? ConfirmResult.Replay(existing)
                    : ConfirmResult.Failed(ConfirmOutcome.KeyReused);
            }

            if (!HoldRequestRules.IsValidHoldId(holdId) || await GetAsync(HoldKey(holdId), ct) is not { } holdItem)
            {
                return ConfirmResult.Failed(ConfirmOutcome.HoldNotFound);
            }
            var hold = ToHold(holdItem);
            if (hold.State == HoldState.Confirmed)
            {
                // A parallel retry with our key can commit between the two
                // reads above. Then the order exists now and is ours.
                if (hold.IdempotencyKey == idempotencyKey && await GetAsync(OrderKey(idempotencyKey), ct) is { } ours)
                {
                    return ConfirmResult.Replay(ToOrder(ours));
                }
                return ConfirmResult.Failed(ConfirmOutcome.ConfirmedWithOtherKey);
            }

            var now = StoreTime.Now(_clock);
            // If the transaction already failed a condition and the re-read
            // above found no order and an unconfirmed hold, then a seat is no
            // longer ours: the hold lapsed and someone else claimed it.
            if (hold.IsExpiredAt(now) || lostCondition)
            {
                return ConfirmResult.Failed(ConfirmOutcome.HoldExpired);
            }
            if (attempt > WriteAttempts)
            {
                // Out of tries, and the reads above found no winner to report.
                throw new SeatStoreBusyException($"hold {holdId} is still contended, try the confirm again", lastConflict);
            }

            var order = new Order(Order.NewId(), idempotencyKey, holdId, hold.EventId, hold.SeatIds, now);
            try
            {
                await _db.TransactWriteItemsAsync(SellTransaction(hold, order, now), ct);
                return ConfirmResult.New(order);
            }
            catch (TransactionCanceledException cancelled) when (Conflicts.HasConditionFailure(cancelled))
            {
                lostCondition = true;
            }
            catch (Exception ex) when (Conflicts.IsConflict(ex))
            {
                // On the last attempt skip the wait: one more pass of the reads
                // above picks up a parallel retry that won in the meantime.
                lastConflict = ex;
                if (attempt < WriteAttempts)
                {
                    await Conflicts.BackoffAsync(attempt, ct);
                }
            }
        }
    }

    public async Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(holdId);
        ct.ThrowIfCancellationRequested();
        if (!HoldRequestRules.IsValidHoldId(holdId) || await GetAsync(HoldKey(holdId), ct) is not { } holdItem)
        {
            return ReleaseOutcome.HoldNotFound;
        }
        var hold = ToHold(holdItem);
        if (hold.State == HoldState.Confirmed)
        {
            return ReleaseOutcome.AlreadySold;
        }

        // One transaction deletes the hold row and frees its seats, so a
        // release either lands whole or leaves the hold in place for a retry.
        // The hold row carries the same ACTIVE condition as confirm, which is
        // what makes release and confirm mutually exclusive.
        var seats = hold.SeatIds.ToList();
        Exception? lastConflict = null;
        for (var attempt = 1; attempt <= WriteAttempts; attempt++)
        {
            try
            {
                await _db.TransactWriteItemsAsync(ReleaseTransaction(hold, seats), ct);
                return ReleaseOutcome.Released;
            }
            catch (TransactionCanceledException cancelled) when (Conflicts.HasConditionFailure(cancelled))
            {
                if (Conflicts.ReasonAt(cancelled, 0)?.Code == Conflicts.ConditionalCheckFailed)
                {
                    // A confirm or another release got to the hold row first.
                    return await GetAsync(HoldKey(holdId), ct) is { } item && ToHold(item).State == HoldState.Confirmed
                        ? ReleaseOutcome.AlreadySold
                        : ReleaseOutcome.HoldNotFound;
                }

                // These seats are no longer ours: the hold lapsed and the
                // sweeper or another buyer took them. Leave them alone.
                var gone = seats
                    .Where((_, i) => Conflicts.ReasonAt(cancelled, i + 1)?.Code == Conflicts.ConditionalCheckFailed)
                    .ToHashSet();
                if (gone.Count == 0)
                {
                    throw new InvalidDataException("Release transaction failed a condition without naming a hold or seat.", cancelled);
                }
                seats.RemoveAll(gone.Contains);
            }
            catch (Exception ex) when (Conflicts.IsConflict(ex))
            {
                lastConflict = ex;
                if (attempt < WriteAttempts)
                {
                    await Conflicts.BackoffAsync(attempt, ct);
                }
            }
        }

        // One final read in case a confirm or another release finished while
        // the last attempt was conflicting.
        if (await GetAsync(HoldKey(holdId), ct) is not { } current)
        {
            return ReleaseOutcome.HoldNotFound;
        }
        if (ToHold(current).State == HoldState.Confirmed)
        {
            return ReleaseOutcome.AlreadySold;
        }

        // Nothing was written, so the hold is still there to release again.
        throw new SeatStoreBusyException($"hold {holdId} is still contended, try the release again", lastConflict);
    }

    private TransactWriteItemsRequest ReleaseTransaction(Hold hold, IReadOnlyList<string> seatIds)
    {
        var items = new List<TransactWriteItem>
        {
            new()
            {
                Delete = new Delete
                {
                    TableName = _table,
                    Key = HoldKey(hold.HoldId),
                    ConditionExpression = "#state = :active",
                    ExpressionAttributeNames = new() { ["#state"] = "state" },
                    ExpressionAttributeValues = new() { [":active"] = S(Active) },
                },
            },
        };

        var seatValues = new Dictionary<string, AttributeValue>
        {
            [":available"] = S(Available),
            [":held"] = S(Held),
            [":hold"] = S(hold.HoldId),
            [":one"] = N(1),
        };
        items.AddRange(seatIds.Select(seatId => new TransactWriteItem
        {
            Update = new Update
            {
                TableName = _table,
                Key = SeatKey(hold.EventId, seatId),
                UpdateExpression = FreeUpdate,
                ConditionExpression = "holdId = :hold AND #status = :held",
                ExpressionAttributeNames = SeatNames,
                ExpressionAttributeValues = seatValues,
            },
        }));

        // A fresh token per attempt, since the seat list can shrink between
        // attempts. It keeps the SDK's own retries of one attempt safe.
        return new TransactWriteItemsRequest { TransactItems = items, ClientRequestToken = Guid.NewGuid().ToString("N") };
    }

    private TransactWriteItemsRequest SellTransaction(Hold hold, Order order, DateTimeOffset now)
    {
        var seatValues = new Dictionary<string, AttributeValue>
        {
            [":hold"] = S(hold.HoldId),
            [":held"] = S(Held),
            [":sold"] = S(Sold),
            [":now"] = Millis(now),
            [":one"] = N(1),
        };

        var items = hold.SeatIds.Select(seatId => new TransactWriteItem
        {
            Update = new Update
            {
                TableName = _table,
                Key = SeatKey(hold.EventId, seatId),
                UpdateExpression = SellUpdate,
                ConditionExpression = SellCondition,
                ExpressionAttributeNames = SeatNames,
                ExpressionAttributeValues = seatValues,
            },
        }).ToList();

        // The confirmed hold row loses its TTL: it is how a retry under a
        // different key learns the hold was already paid for.
        items.Add(new TransactWriteItem
        {
            Update = new Update
            {
                TableName = _table,
                Key = HoldKey(hold.HoldId),
                UpdateExpression = "SET #state = :confirmed, idempotencyKey = :key REMOVE #ttl",
                ConditionExpression = "#state = :active",
                ExpressionAttributeNames = new() { ["#state"] = "state", ["#ttl"] = "ttl" },
                ExpressionAttributeValues = new()
                {
                    [":confirmed"] = S(Confirmed),
                    [":active"] = S(Active),
                    [":key"] = S(order.IdempotencyKey),
                },
            },
        });

        items.Add(new TransactWriteItem
        {
            Put = new Put
            {
                TableName = _table,
                Item = NewOrder(order),
                ConditionExpression = "attribute_not_exists(PK)",
            },
        });

        // The token makes the SDK's own retries of this exact request safe:
        // DynamoDB treats a repeat within ten minutes as the same transaction.
        return new TransactWriteItemsRequest { TransactItems = items, ClientRequestToken = order.OrderId };
    }

    private async Task<Dictionary<string, AttributeValue>?> GetAsync(Dictionary<string, AttributeValue> key, CancellationToken ct)
    {
        var response = await _db.GetItemAsync(new GetItemRequest { TableName = _table, Key = key, ConsistentRead = true }, ct);
        return response.Item is { Count: > 0 } item ? item : null;
    }
}
