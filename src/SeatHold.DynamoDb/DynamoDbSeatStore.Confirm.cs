using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using SeatHold.Core;
using static SeatHold.DynamoDb.Items;

namespace SeatHold.DynamoDb;

public sealed partial class DynamoDbSeatStore
{
    // Payment callbacks for one hold can arrive in a burst, and each of them
    // conflicts with the transaction of the one in front, so allow more tries.
    private const int ConfirmAttempts = 12;

    public async Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default)
    {
        if (!HoldRequestRules.IsValidIdempotencyKey(idempotencyKey))
        {
            throw new ArgumentException("idempotency key must be 1 to 128 characters", nameof(idempotencyKey));
        }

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

            if (await GetAsync(HoldKey(holdId), ct) is not { } holdItem)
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
            if (attempt > ConfirmAttempts)
            {
                // Out of tries, and the reads above found no winner to report.
                throw new SeatStoreBusyException($"hold {holdId} is still contended, try the confirm again", lastConflict);
            }

            var order = new Order(Guid.NewGuid().ToString("N"), idempotencyKey, holdId, hold.EventId, hold.SeatIds, now);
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
                if (attempt < ConfirmAttempts)
                {
                    await Conflicts.BackoffAsync(attempt, ct);
                }
            }
        }
    }

    public async Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default)
    {
        // Deleting the hold row first, on the condition that it is still
        // active, is what makes release and confirm mutually exclusive: the
        // confirm transaction carries the same condition on the same row.
        Dictionary<string, AttributeValue>? deleted;
        try
        {
            // A confirm transaction in flight on the row makes the delete fail
            // with a conflict rather than a condition, so wait it out.
            deleted = await Conflicts.RetryAsync<Dictionary<string, AttributeValue>?>(async () => (await _db.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = _table,
                Key = HoldKey(holdId),
                ConditionExpression = "#state = :active",
                ExpressionAttributeNames = new() { ["#state"] = "state" },
                ExpressionAttributeValues = new() { [":active"] = S(Active) },
                ReturnValues = ReturnValue.ALL_OLD,
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
            }, ct)).Attributes, whenStillConflicting: () => null, ct);
        }
        catch (ConditionalCheckFailedException lost)
        {
            return lost.Item is { Count: > 0 } ? ReleaseOutcome.AlreadySold : ReleaseOutcome.HoldNotFound;
        }

        if (deleted is null)
        {
            return await GetAsync(HoldKey(holdId), ct) switch
            {
                null => ReleaseOutcome.HoldNotFound,
                var item when ToHold(item).State == HoldState.Confirmed => ReleaseOutcome.AlreadySold,
                _ => throw new SeatStoreBusyException($"hold {holdId} is still contended, try the release again"),
            };
        }

        var hold = ToHold(deleted);
        foreach (var seatId in hold.SeatIds)
        {
            // If this fails halfway the remaining seats simply lapse at expiry.
            await FreeSeatAsync(SeatKey(hold.EventId, seatId), holdId, null, null, ct);
        }
        return ReleaseOutcome.Released;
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
