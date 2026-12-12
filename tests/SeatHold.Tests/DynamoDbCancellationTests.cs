using System.Globalization;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Time.Testing;
using SeatHold.Core;
using SeatHold.DynamoDb;

namespace SeatHold.Tests;

public sealed class DynamoDbCancellationTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Short_cancellation_reasons_on_hold_still_return_a_domain_result()
    {
        using var client = new StubDynamoClient
        {
            OnTransactWrite = _ => throw new TransactionCanceledException("cancelled")
            {
                CancellationReasons =
                [
                    new CancellationReason
                    {
                        Code = "ConditionalCheckFailed",
                        Item = new Dictionary<string, AttributeValue> { ["PK"] = new("EVENT#gig") },
                    },
                ],
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.TryHoldAsync("gig", ["A-1", "A-2", "A-3"]);

        Assert.Equal(HoldOutcome.SeatsTaken, result.Outcome);
        Assert.Equal(["A-1"], result.FailedSeats);
    }

    [Fact]
    public async Task Unmatched_condition_failure_on_hold_falls_back_to_all_requested_seats()
    {
        using var client = new StubDynamoClient
        {
            OnTransactWrite = _ => throw new TransactionCanceledException("cancelled")
            {
                CancellationReasons =
                [
                    new CancellationReason { Code = "None" },
                    new CancellationReason { Code = "None" },
                    new CancellationReason { Code = "ConditionalCheckFailed" },
                ],
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.TryHoldAsync("gig", ["A-1", "A-2"]);

        Assert.Equal(HoldOutcome.SeatsTaken, result.Outcome);
        Assert.Equal(["A-1", "A-2"], result.FailedSeats);
    }

    [Fact]
    public async Task Short_cancellation_reasons_on_release_drop_the_named_seat_and_retry()
    {
        var requests = new List<TransactWriteItemsRequest>();
        using var client = new StubDynamoClient
        {
            OnGetItem = _ => new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1", "A-2"]) },
            OnTransactWrite = request =>
            {
                requests.Add(request);
                if (requests.Count == 1)
                {
                    throw new TransactionCanceledException("cancelled")
                    {
                        CancellationReasons =
                        [
                            new CancellationReason { Code = "None" },
                            new CancellationReason { Code = "ConditionalCheckFailed" },
                        ],
                    };
                }
                return new TransactWriteItemsResponse();
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var outcome = await store.ReleaseAsync("h1");

        Assert.Equal(ReleaseOutcome.Released, outcome);
        Assert.Equal(2, requests.Count);
        Assert.Equal(3, requests[0].TransactItems.Count);
        Assert.Equal(2, requests[1].TransactItems.Count);
        Assert.Equal("HOLD#h1", requests[1].TransactItems[0].Delete.Key["PK"].S);
        Assert.Equal("SEAT#A-2", requests[1].TransactItems[1].Update.Key["SK"].S);
        Assert.NotEqual(requests[0].ClientRequestToken, requests[1].ClientRequestToken);
    }

    [Fact]
    public async Task Release_with_unmatched_condition_failure_fails_loudly_without_spinning()
    {
        var attempts = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ => new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1"]) },
            OnTransactWrite = _ =>
            {
                attempts++;
                throw new TransactionCanceledException("cancelled")
                {
                    CancellationReasons =
                    [
                        new CancellationReason { Code = "None" },
                        new CancellationReason { Code = "None" },
                        new CancellationReason { Code = "ConditionalCheckFailed" },
                    ],
                };
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReleaseAsync("h1"));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Corrupt_hold_state_throws_invalid_data()
    {
        var item = ActiveHoldItem("h1", "gig", ["A-1"]);
        item["state"] = new("UNKNOWN");
        using var client = new StubDynamoClient { OnGetItem = _ => new GetItemResponse { Item = item } };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReleaseAsync("h1"));
    }

    [Fact]
    public async Task Missing_hold_attribute_throws_invalid_data()
    {
        var item = ActiveHoldItem("h1", "gig", ["A-1"]);
        item.Remove("seats");
        using var client = new StubDynamoClient { OnGetItem = _ => new GetItemResponse { Item = item } };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReleaseAsync("h1"));
    }

    [Fact]
    public async Task Held_seat_without_expiry_throws_invalid_data()
    {
        var item = new Dictionary<string, AttributeValue>
        {
            ["PK"] = new("EVENT#gig"),
            ["SK"] = new("SEAT#A-1"),
            ["status"] = new("HELD"),
            ["holdId"] = new("h1"),
            ["version"] = new() { N = "1" },
        };
        using var client = new StubDynamoClient { OnQuery = _ => new QueryResponse { Items = [item] } };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetSeatMapAsync("gig"));
    }

    [Fact]
    public async Task Release_after_conflicts_rereads_hold_and_reports_already_sold()
    {
        var reads = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ =>
            {
                reads++;
                var item = ActiveHoldItem("h1", "gig", ["A-1"]);
                if (reads > 1)
                {
                    item["state"] = new("CONFIRMED");
                }
                return new GetItemResponse { Item = item };
            },
            OnTransactWrite = _ => throw new TransactionConflictException("conflict"),
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var outcome = await store.ReleaseAsync("h1");

        Assert.Equal(ReleaseOutcome.AlreadySold, outcome);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Release_after_conflicts_rereads_hold_and_reports_not_found()
    {
        var reads = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ =>
            {
                reads++;
                return new GetItemResponse { Item = reads == 1 ? ActiveHoldItem("h1", "gig", ["A-1"]) : [] };
            },
            OnTransactWrite = _ => throw new TransactionConflictException("conflict"),
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var outcome = await store.ReleaseAsync("h1");

        Assert.Equal(ReleaseOutcome.HoldNotFound, outcome);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Release_after_conflicts_still_active_throws_busy()
    {
        var reads = 0;
        var attempts = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ =>
            {
                reads++;
                return new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1"]) };
            },
            OnTransactWrite = _ =>
            {
                attempts++;
                throw new TransactionConflictException("conflict");
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        await Assert.ThrowsAsync<SeatStoreBusyException>(() => store.ReleaseAsync("h1"));
        Assert.Equal(2, reads);
        Assert.Equal(12, attempts);
    }

    [Fact]
    public async Task Release_hold_condition_failure_rereads_confirmed_hold_as_already_sold()
    {
        var reads = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ =>
            {
                reads++;
                var item = ActiveHoldItem("h1", "gig", ["A-1"]);
                if (reads > 1)
                {
                    item["state"] = new("CONFIRMED");
                }
                return new GetItemResponse { Item = item };
            },
            OnTransactWrite = _ => throw new TransactionCanceledException("cancelled")
            {
                CancellationReasons = [new CancellationReason { Code = "ConditionalCheckFailed" }],
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var outcome = await store.ReleaseAsync("h1");

        Assert.Equal(ReleaseOutcome.AlreadySold, outcome);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Release_hold_condition_failure_rereads_missing_hold_as_not_found()
    {
        var reads = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ =>
            {
                reads++;
                return new GetItemResponse { Item = reads == 1 ? ActiveHoldItem("h1", "gig", ["A-1"]) : [] };
            },
            OnTransactWrite = _ => throw new TransactionCanceledException("cancelled")
            {
                CancellationReasons = [new CancellationReason { Code = "ConditionalCheckFailed" }],
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var outcome = await store.ReleaseAsync("h1");

        Assert.Equal(ReleaseOutcome.HoldNotFound, outcome);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Confirm_after_12_conflicts_throws_busy()
    {
        var attempts = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = req => req.Key["PK"].S.StartsWith("ORDER#", StringComparison.Ordinal)
                ? new GetItemResponse { Item = [] }
                : new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1"]) },
            OnTransactWrite = _ =>
            {
                attempts++;
                throw new TransactionConflictException("conflict");
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        await Assert.ThrowsAsync<SeatStoreBusyException>(() => store.ConfirmAsync("h1", "pay-1"));
        Assert.Equal(12, attempts);
    }

    [Fact]
    public async Task Confirm_after_12_conflicts_rereads_order_and_replays()
    {
        var attempts = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = req =>
            {
                if (req.Key["PK"].S.StartsWith("ORDER#", StringComparison.Ordinal))
                {
                    return new GetItemResponse
                    {
                        Item = attempts == 12 ? OrderItem("ord-1", "pay-1", "h1", "gig", ["A-1"]) : [],
                    };
                }
                return new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1"]) };
            },
            OnTransactWrite = _ =>
            {
                attempts++;
                throw new TransactionConflictException("conflict");
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.ConfirmAsync("h1", "pay-1");

        Assert.Equal(ConfirmOutcome.AlreadyConfirmed, result.Outcome);
        Assert.Equal("ord-1", result.Order?.OrderId);
        Assert.Equal(12, attempts);
    }

    [Fact]
    public async Task Confirm_condition_failure_with_still_active_hold_reports_expired()
    {
        var attempts = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = req => req.Key["PK"].S.StartsWith("ORDER#", StringComparison.Ordinal)
                ? new GetItemResponse { Item = [] }
                : new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1"]) },
            OnTransactWrite = _ =>
            {
                attempts++;
                throw new TransactionCanceledException("cancelled")
                {
                    CancellationReasons = [new CancellationReason { Code = "ConditionalCheckFailed" }],
                };
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.ConfirmAsync("h1", "pay-1");

        Assert.Equal(ConfirmOutcome.HoldExpired, result.Outcome);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Confirm_reread_of_confirmed_hold_with_same_key_replays_order()
    {
        var orderReads = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = req =>
            {
                if (req.Key["PK"].S.StartsWith("ORDER#", StringComparison.Ordinal))
                {
                    orderReads++;
                    return new GetItemResponse
                    {
                        Item = orderReads == 1 ? [] : OrderItem("ord-1", "pay-1", "h1", "gig", ["A-1"]),
                    };
                }
                var hold = ActiveHoldItem("h1", "gig", ["A-1"]);
                hold["state"] = new("CONFIRMED");
                hold["idempotencyKey"] = new("pay-1");
                return new GetItemResponse { Item = hold };
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.ConfirmAsync("h1", "pay-1");

        Assert.Equal(ConfirmOutcome.AlreadyConfirmed, result.Outcome);
        Assert.Equal("ord-1", result.Order?.OrderId);
        Assert.Equal(2, orderReads);
    }

    [Fact]
    public async Task Confirm_reread_of_confirmed_hold_with_other_key_reports_conflict()
    {
        using var client = new StubDynamoClient
        {
            OnGetItem = req =>
            {
                if (req.Key["PK"].S.StartsWith("ORDER#", StringComparison.Ordinal))
                {
                    return new GetItemResponse { Item = [] };
                }
                var hold = ActiveHoldItem("h1", "gig", ["A-1"]);
                hold["state"] = new("CONFIRMED");
                hold["idempotencyKey"] = new("pay-other");
                return new GetItemResponse { Item = hold };
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.ConfirmAsync("h1", "pay-1");

        Assert.Equal(ConfirmOutcome.ConfirmedWithOtherKey, result.Outcome);
    }

    [Fact]
    public async Task Get_seat_map_paginates_until_last_evaluated_key_is_empty()
    {
        var queries = new List<QueryRequest>();
        var cursor = new Dictionary<string, AttributeValue>
        {
            ["PK"] = new("EVENT#gig"),
            ["SK"] = new("SEAT#B-1"),
        };
        using var client = new StubDynamoClient
        {
            OnQuery = req =>
            {
                queries.Add(req);
                return queries.Count == 1
                    ? new QueryResponse { Items = [AvailableSeatItem("gig", "B-1")], LastEvaluatedKey = cursor }
                    : new QueryResponse { Items = [AvailableSeatItem("gig", "A-2")] };
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var seats = await store.GetSeatMapAsync("gig");

        Assert.Equal(2, queries.Count);
        Assert.Null(queries[0].ExclusiveStartKey);
        Assert.Equal(cursor, queries[1].ExclusiveStartKey);
        Assert.Equal(["A-2", "B-1"], seats.Select(s => s.SeatId).ToArray());
    }

    [Fact]
    public async Task Sweep_paginates_scans_until_last_evaluated_key_is_empty()
    {
        var scans = new List<ScanRequest>();
        var freed = new List<string>();
        var cursor = new Dictionary<string, AttributeValue>
        {
            ["PK"] = new("EVENT#gig"),
            ["SK"] = new("SEAT#A-1"),
        };
        using var client = new StubDynamoClient
        {
            OnScan = req =>
            {
                scans.Add(req);
                return scans.Count == 1
                    ? new ScanResponse { Items = [SweepItem("gig", "A-1", "h1")], LastEvaluatedKey = cursor }
                    : new ScanResponse { Items = [SweepItem("gig", "A-2", "h2")] };
            },
            OnUpdateItem = req =>
            {
                freed.Add(req.Key["SK"].S);
                return new UpdateItemResponse();
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var reset = await store.SweepExpiredHoldsAsync();

        Assert.Equal(2, reset);
        Assert.Equal(2, scans.Count);
        Assert.Null(scans[0].ExclusiveStartKey);
        Assert.Equal(cursor, scans[1].ExclusiveStartKey);
        Assert.Equal(["SEAT#A-1", "SEAT#A-2"], freed);
    }

    [Fact]
    public async Task Dynamo_store_snapshots_options_and_returns_read_only_order_seats()
    {
        var options = new SeatHoldOptions { HoldDuration = TimeSpan.FromMinutes(2), MaxSeatsPerHold = 1 };
        using var client = new StubDynamoClient
        {
            OnGetItem = _ => new GetItemResponse { Item = OrderItem("ord-1", "pay-1", "h1", "gig", ["A-1"]) },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock, options);
        options.MaxSeatsPerHold = 10;

        await Assert.ThrowsAsync<ArgumentException>(() => store.TryHoldAsync("gig", ["A-1", "A-2"]));
        var replay = await store.ConfirmAsync("h1", "pay-1");
        Assert.Throws<NotSupportedException>(() => ((IList<string>)replay.Order!.SeatIds)[0] = "Z-9");
    }

    private Dictionary<string, AttributeValue> ActiveHoldItem(string holdId, string eventId, IReadOnlyList<string> seats) => new()
    {
        ["PK"] = new($"HOLD#{holdId}"),
        ["SK"] = new("HOLD"),
        ["eventId"] = new(eventId),
        ["seats"] = new() { L = seats.Select(s => new AttributeValue(s)).ToList() },
        ["expiresAt"] = new() { N = _clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
        ["state"] = new("ACTIVE"),
    };

    private Dictionary<string, AttributeValue> OrderItem(
        string orderId, string idempotencyKey, string holdId, string eventId, IReadOnlyList<string> seats) =>
        new()
        {
            ["PK"] = new($"ORDER#{idempotencyKey}"),
            ["SK"] = new("ORDER"),
            ["orderId"] = new(orderId),
            ["holdId"] = new(holdId),
            ["eventId"] = new(eventId),
            ["seats"] = new() { L = seats.Select(s => new AttributeValue(s)).ToList() },
            ["confirmedAt"] = new() { N = _clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
        };

    private static Dictionary<string, AttributeValue> AvailableSeatItem(string eventId, string seatId) => new()
    {
        ["PK"] = new($"EVENT#{eventId}"),
        ["SK"] = new($"SEAT#{seatId}"),
        ["status"] = new("AVAILABLE"),
        ["version"] = new() { N = "0" },
    };

    private static Dictionary<string, AttributeValue> SweepItem(string eventId, string seatId, string holdId) => new()
    {
        ["PK"] = new($"EVENT#{eventId}"),
        ["SK"] = new($"SEAT#{seatId}"),
        ["holdId"] = new(holdId),
    };
}
