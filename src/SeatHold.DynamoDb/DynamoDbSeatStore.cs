using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Logging;
using SeatHold.Core;
using static SeatHold.DynamoDb.Items;

namespace SeatHold.DynamoDb;

/// <summary>
/// The real store. Every decision about who gets a seat is a DynamoDB
/// condition expression evaluated on the write itself, so two API instances
/// (or two hundred) can serve the same event without coordinating.
/// </summary>
public sealed partial class DynamoDbSeatStore : ISeatStore
{
    // A seat can be taken when it is free or its hold lapsed. "status" is a
    // DynamoDB reserved word, hence the #status placeholder.
    private const string ClaimCondition =
        "attribute_exists(PK) AND (#status = :available OR (#status = :held AND holdExpiresAt < :now))";

    private const string ClaimUpdate =
        "SET #status = :held, holdId = :hold, holdExpiresAt = :expires ADD #version :one";

    private const string SellCondition = "holdId = :hold AND #status = :held AND holdExpiresAt >= :now";

    private const string SellUpdate = "SET #status = :sold REMOVE holdExpiresAt ADD #version :one";

    private const string FreeUpdate = "SET #status = :available REMOVE holdId, holdExpiresAt ADD #version :one";

    private static readonly Dictionary<string, string> SeatNames = new()
    {
        ["#status"] = "status",
        ["#version"] = "version",
    };

    private readonly IAmazonDynamoDB _db;
    private readonly string _table;
    private readonly TimeProvider _clock;
    private readonly SeatHoldOptions _options;
    private readonly ILogger<DynamoDbSeatStore>? _log;

    public DynamoDbSeatStore(
        IAmazonDynamoDB db,
        string tableName,
        TimeProvider clock,
        SeatHoldOptions? options)
        : this(db, tableName, clock, options, null)
    {
    }

    public DynamoDbSeatStore(
        IAmazonDynamoDB db,
        string tableName,
        TimeProvider clock,
        SeatHoldOptions? options = null,
        ILogger<DynamoDbSeatStore>? log = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(clock);
        _db = db;
        _table = tableName;
        _clock = clock;
        _log = log;
        var resolved = options ?? new SeatHoldOptions();
        if (resolved.HoldDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), resolved.HoldDuration, "HoldDuration must be positive.");
        }
        if (resolved.MaxSeatsPerHold is < 1 or > SeatHoldOptions.MaxSeatsLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), resolved.MaxSeatsPerHold, $"MaxSeatsPerHold must be 1 to {SeatHoldOptions.MaxSeatsLimit}.");
        }
        _options = new SeatHoldOptions
        {
            HoldDuration = resolved.HoldDuration,
            MaxSeatsPerHold = resolved.MaxSeatsPerHold,
        };
    }

    public async Task<int> CreateSeatsAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default)
    {
        HoldRequestRules.CheckEventId(eventId);
        HoldRequestRules.CheckSeedSeatIds(seatIds);

        // BatchWriteItem would be quicker but cannot carry a condition, and
        // reseeding must never reset a seat that is already held or sold.
        var created = 0;
        await Parallel.ForEachAsync(seatIds, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct },
            async (seatId, token) =>
            {
                try
                {
                    await _db.PutItemAsync(new PutItemRequest
                    {
                        TableName = _table,
                        Item = NewSeat(eventId, seatId),
                        ConditionExpression = "attribute_not_exists(PK)",
                    }, token);
                    Interlocked.Increment(ref created);
                }
                catch (ConditionalCheckFailedException)
                {
                }
            });
        return created;
    }

    public async Task<HoldResult> TryHoldAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default)
    {
        HoldRequestRules.CheckEventId(eventId);
        var problem = HoldRequestRules.Problem(seatIds, _options.MaxSeatsPerHold);
        if (problem is not null)
        {
            throw new ArgumentException(problem, nameof(seatIds));
        }

        return await Conflicts.RetryAsync(
            () => seatIds.Count == 1
                ? HoldOneAsync(eventId, seatIds[0], ct)
                : HoldManyAsync(eventId, seatIds, ct),
            // A seat stuck in someone else's in-flight transaction is, for
            // this buyer, a seat that was not free. Name only those seats.
            whenStillConflicting: conflict => HoldResult.Taken(Conflicts.SeatsIn(conflict, seatIds)),
            ct);
    }

    public async Task<IReadOnlyList<Seat>> GetSeatMapAsync(string eventId, CancellationToken ct = default)
    {
        HoldRequestRules.CheckEventId(eventId);
        var now = StoreTime.Now(_clock);
        var seats = new List<Seat>();
        Dictionary<string, AttributeValue>? start = null;
        do
        {
            var page = await _db.QueryAsync(new QueryRequest
            {
                TableName = _table,
                KeyConditionExpression = "PK = :pk AND begins_with(SK, :seat)",
                ExpressionAttributeValues = new()
                {
                    [":pk"] = S($"{EventPrefix}{eventId}"),
                    [":seat"] = S(SeatPrefix),
                },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, ct);
            seats.AddRange((page.Items ?? []).Select(i => ToSeat(i).AsSeenAt(now)));
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        } while (start is not null);

        seats.Sort((a, b) => SeatIds.Order.Compare(a.SeatId, b.SeatId));
        return seats;
    }

    public async Task<int> SweepExpiredHoldsAsync(CancellationToken ct = default)
    {
        var now = StoreTime.Now(_clock);
        var reset = 0;
        Dictionary<string, AttributeValue>? start = null;

        // A Scan is fine at demo size. With many events I would put a sparse
        // GSI on holdExpiresAt and query only the seats that are held.
        do
        {
            var page = await _db.ScanAsync(new ScanRequest
            {
                TableName = _table,
                FilterExpression = "begins_with(SK, :seat) AND #status = :held AND holdExpiresAt < :now",
                ProjectionExpression = "PK, SK, holdId",
                ExpressionAttributeNames = new() { ["#status"] = "status" },
                ExpressionAttributeValues = new()
                {
                    [":seat"] = S(SeatPrefix),
                    [":held"] = S(Held),
                    [":now"] = Millis(now),
                },
                ConsistentRead = true,
                ExclusiveStartKey = start,
            }, ct);

            foreach (var item in page.Items ?? [])
            {
                if (!item.TryGetValue("PK", out var pk) ||
                    !item.TryGetValue("SK", out var sk) ||
                    !item.TryGetValue("holdId", out var holdId) ||
                    string.IsNullOrEmpty(holdId.S))
                {
                    _log?.LogWarning("Skipping malformed expired seat row during sweep");
                    continue;
                }
                var key = new Dictionary<string, AttributeValue> { ["PK"] = pk, ["SK"] = sk };
                if (await FreeSeatAsync(key, holdId.S, "holdExpiresAt < :now", now, ct))
                {
                    reset++;
                }
            }
            start = page.LastEvaluatedKey is { Count: > 0 } next ? next : null;
        } while (start is not null);

        return reset;
    }

    private async Task<HoldResult> HoldOneAsync(string eventId, string seatId, CancellationToken ct)
    {
        var now = StoreTime.Now(_clock);
        var hold = Hold.Create(eventId, [seatId], now, _options.HoldDuration);

        // One seat needs no transaction: a single conditional UpdateItem is
        // the whole race, at half the write cost of a transaction.
        try
        {
            await _db.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = _table,
                Key = SeatKey(eventId, seatId),
                UpdateExpression = ClaimUpdate,
                ConditionExpression = ClaimCondition,
                ExpressionAttributeNames = SeatNames,
                ExpressionAttributeValues = ClaimValues(hold, now),
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
            }, ct);
        }
        catch (ConditionalCheckFailedException lost)
        {
            // If the SDK retried after a lost response, the "old" item can be
            // our own successful write. That is a win, not a loss.
            if (lost.Item is { Count: > 0 } current && current.TryGetValue("holdId", out var owner) && owner.S == hold.HoldId)
            {
                return await SaveHoldRecordAsync(hold, ct);
            }
            return lost.Item is { Count: > 0 } ? HoldResult.Taken([seatId]) : HoldResult.Unknown([seatId]);
        }

        return await SaveHoldRecordAsync(hold, ct);
    }

    private async Task<HoldResult> SaveHoldRecordAsync(Hold hold, CancellationToken ct)
    {
        var seatId = hold.SeatIds[0];
        try
        {
            await _db.PutItemAsync(new PutItemRequest { TableName = _table, Item = NewHold(hold) }, ct);
        }
        catch
        {
            // Without its hold record nobody can confirm the seat, so hand it
            // back now rather than leaving it dead until the hold duration lapses. If that
            // fails too the seat lapses at expiry; the first error is the one
            // worth reporting.
            try
            {
                await FreeSeatAsync(SeatKey(hold.EventId, seatId), hold.HoldId, null, null, CancellationToken.None);
            }
            catch (Exception compensationEx)
            {
                _log?.LogWarning(
                    compensationEx,
                    "Failed to free seat {SeatId} for event {EventId} after hold {HoldId} save failed",
                    seatId,
                    hold.EventId,
                    hold.HoldId);
            }
            throw;
        }
        return HoldResult.Won(hold);
    }

    private async Task<HoldResult> HoldManyAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct)
    {
        // One clock read for the whole transaction, so every seat is judged
        // against the same instant the hold's expiry was computed from.
        var now = StoreTime.Now(_clock);
        var hold = Hold.Create(eventId, seatIds, now, _options.HoldDuration);
        var values = ClaimValues(hold, now);
        var items = seatIds.Select(seatId => new TransactWriteItem
        {
            Update = new Update
            {
                TableName = _table,
                Key = SeatKey(eventId, seatId),
                UpdateExpression = ClaimUpdate,
                ConditionExpression = ClaimCondition,
                ExpressionAttributeNames = SeatNames,
                ExpressionAttributeValues = values,
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD,
            },
        }).ToList();
        items.Add(new TransactWriteItem { Put = new Put { TableName = _table, Item = NewHold(hold) } });

        try
        {
            await _db.TransactWriteItemsAsync(
                new TransactWriteItemsRequest { TransactItems = items, ClientRequestToken = hold.HoldId }, ct);
            return HoldResult.Won(hold);
        }
        catch (TransactionCanceledException cancelled) when (Conflicts.HasConditionFailure(cancelled))
        {
            // Reasons line up with the items we sent; the last one is the hold row.
            // A failed condition with no old item means the seat does not exist.
            var taken = new List<string>();
            var missing = new List<string>();
            for (var i = 0; i < seatIds.Count; i++)
            {
                var reason = Conflicts.ReasonAt(cancelled, i);
                if (reason?.Code == Conflicts.ConditionalCheckFailed)
                {
                    (reason.Item is { Count: > 0 } ? taken : missing).Add(seatIds[i]);
                }
            }
            if (missing.Count > 0)
            {
                return HoldResult.Unknown(missing);
            }
            return taken.Count > 0 ? HoldResult.Taken(taken) : HoldResult.Taken(seatIds);
        }
    }

    private static Dictionary<string, AttributeValue> ClaimValues(Hold hold, DateTimeOffset now) => new()
    {
        [":available"] = S(Available),
        [":held"] = S(Held),
        [":hold"] = S(hold.HoldId),
        [":expires"] = Millis(hold.ExpiresAt),
        [":now"] = Millis(now),
        [":one"] = N(1),
    };

    /// <summary>
    /// Puts one seat back to available if it still carries this hold id.
    /// Returns false when someone else got there first, which is fine.
    /// </summary>
    private async Task<bool> FreeSeatAsync(
        Dictionary<string, AttributeValue> key, string holdId, string? extraCondition, DateTimeOffset? now, CancellationToken ct)
    {
        var values = new Dictionary<string, AttributeValue>
        {
            [":available"] = S(Available),
            [":held"] = S(Held),
            [":hold"] = S(holdId),
            [":one"] = N(1),
        };
        if (now is { } at)
        {
            values[":now"] = Millis(at);
        }
        var condition = "holdId = :hold AND #status = :held" + (extraCondition is null ? "" : $" AND {extraCondition}");

        try
        {
            return await Conflicts.RetryAsync(async () =>
            {
                await _db.UpdateItemAsync(new UpdateItemRequest
                {
                    TableName = _table,
                    Key = key,
                    UpdateExpression = FreeUpdate,
                    ConditionExpression = condition,
                    ExpressionAttributeNames = SeatNames,
                    ExpressionAttributeValues = values,
                }, ct);
                return true;
            }, whenStillConflicting: _ => false, ct);
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }
}
