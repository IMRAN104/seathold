using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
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
        var attempts = 0;
        using var client = new StubDynamoClient
        {
            OnGetItem = _ => new GetItemResponse { Item = ActiveHoldItem("h1", "gig", ["A-1", "A-2"]) },
            OnTransactWrite = _ =>
            {
                attempts++;
                if (attempts == 1)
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
        Assert.Equal(2, attempts);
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

    private Dictionary<string, AttributeValue> ActiveHoldItem(string holdId, string eventId, IReadOnlyList<string> seats) => new()
    {
        ["PK"] = new($"HOLD#{holdId}"),
        ["SK"] = new("HOLD"),
        ["eventId"] = new(eventId),
        ["seats"] = new() { L = seats.Select(s => new AttributeValue(s)).ToList() },
        ["expiresAt"] = new() { N = _clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) },
        ["state"] = new("ACTIVE"),
    };

    private sealed class StubDynamoClient() : AmazonDynamoDBClient(
        new BasicAWSCredentials("local", "local"),
        new AmazonDynamoDBConfig { ServiceURL = "http://localhost:1", AuthenticationRegion = "us-east-1" })
    {
        public Func<GetItemRequest, GetItemResponse>? OnGetItem { get; init; }

        public Func<QueryRequest, QueryResponse>? OnQuery { get; init; }

        public Func<TransactWriteItemsRequest, TransactWriteItemsResponse>? OnTransactWrite { get; init; }

        public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult((OnGetItem ?? throw new InvalidOperationException("unexpected GetItemAsync"))(request));

        public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult((OnQuery ?? throw new InvalidOperationException("unexpected QueryAsync"))(request));

        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
            TransactWriteItemsRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult((OnTransactWrite ?? throw new InvalidOperationException("unexpected TransactWriteItemsAsync"))(request));
    }
}
