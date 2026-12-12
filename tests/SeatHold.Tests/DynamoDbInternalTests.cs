using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using SeatHold.Core;
using SeatHold.DynamoDb;

namespace SeatHold.Tests;

public sealed class DynamoDbInternalTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Items_to_seat_rejects_corrupt_fields()
    {
        Assert.Throws<InvalidDataException>(() => Items.ToSeat(MutateSeat(i => i["PK"] = new("BAD#gig"))));
        Assert.Throws<InvalidDataException>(() => Items.ToSeat(MutateSeat(i => i["SK"] = new("BAD#A-1"))));
        Assert.Throws<InvalidDataException>(() => Items.ToSeat(MutateSeat(i => i["PK"] = new() { N = "1" })));
        Assert.Throws<InvalidDataException>(() => Items.ToSeat(MutateSeat(i => i["status"] = new("BOGUS"))));
        Assert.Throws<InvalidDataException>(() => Items.ToSeat(MutateSeat(i => i["version"] = new("nope"))));
        Assert.Throws<InvalidDataException>(() => Items.ToSeat(MutateSeat(i => i.Remove("version"))));
    }

    [Fact]
    public void Items_to_hold_and_order_reject_corrupt_fields()
    {
        var hold = new Hold("h1", "gig", ["A-1"], _clock.GetUtcNow().AddMinutes(5));
        var badHoldPrefix = Items.NewHold(hold);
        badHoldPrefix["PK"] = new("BAD#h1");
        Assert.Throws<InvalidDataException>(() => Items.ToHold(badHoldPrefix));

        var badSeatsType = Items.NewHold(hold);
        badSeatsType["seats"] = new("A-1");
        Assert.Throws<InvalidDataException>(() => Items.ToHold(badSeatsType));

        var badSeatElement = Items.NewHold(hold);
        badSeatElement["seats"] = new() { L = [new() { N = "1" }] };
        Assert.Throws<InvalidDataException>(() => Items.ToHold(badSeatElement));

        var order = new Order("ord-1", "pay-1", "h1", "gig", ["A-1"], _clock.GetUtcNow());
        var badOrderPrefix = Items.NewOrder(order);
        badOrderPrefix["PK"] = new("BAD#pay-1");
        Assert.Throws<InvalidDataException>(() => Items.ToOrder(badOrderPrefix));

        var badOrderTime = Items.NewOrder(order);
        badOrderTime["confirmedAt"] = new("not-a-number");
        Assert.Throws<InvalidDataException>(() => Items.ToOrder(badOrderTime));
    }

    [Fact]
    public void Conflicts_handles_null_reasons_fallbacks_and_mixed_codes()
    {
        string[] seats = ["A-1", "A-2"];

        Assert.Equal(seats, Conflicts.SeatsIn(new TransactionConflictException("busy"), seats));
        Assert.Equal(seats, Conflicts.SeatsIn(new TransactionCanceledException("cancelled") { CancellationReasons = null }, seats));
        Assert.Equal(seats, Conflicts.SeatsIn(new TransactionCanceledException("cancelled")
        {
            CancellationReasons = [new CancellationReason { Code = "None" }],
        }, seats));

        var nullReasons = new TransactionCanceledException("cancelled") { CancellationReasons = null };
        Assert.False(Conflicts.HasConditionFailure(nullReasons));
        Assert.False(Conflicts.IsConflict(nullReasons));

        var mixed = new TransactionCanceledException("cancelled")
        {
            CancellationReasons =
            [
                new CancellationReason { Code = "ConditionalCheckFailed" },
                new CancellationReason { Code = "TransactionConflict" },
            ],
        };
        Assert.True(Conflicts.HasConditionFailure(mixed));
        Assert.False(Conflicts.IsConflict(mixed));
        Assert.False(Conflicts.IsConflict(new InvalidOperationException("other")));
    }

    [Fact]
    public async Task Single_seat_hold_returns_unknown_when_condition_failure_has_no_old_item()
    {
        using var client = new StubDynamoClient
        {
            OnUpdateItem = _ => throw new ConditionalCheckFailedException("missing"),
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.TryHoldAsync("gig", ["Z-9"]);

        Assert.Equal(HoldOutcome.UnknownSeats, result.Outcome);
        Assert.Equal(["Z-9"], result.FailedSeats);
    }

    [Fact]
    public async Task Single_seat_hold_treats_own_hold_id_in_old_item_as_a_win()
    {
        var savedHold = false;
        using var client = new StubDynamoClient
        {
            OnUpdateItem = req => throw new ConditionalCheckFailedException("retried")
            {
                Item = new Dictionary<string, AttributeValue>
                {
                    ["holdId"] = req.ExpressionAttributeValues[":hold"],
                },
            },
            OnPutItem = _ =>
            {
                savedHold = true;
                return new PutItemResponse();
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.TryHoldAsync("gig", ["A-1"]);

        Assert.Equal(HoldOutcome.Held, result.Outcome);
        Assert.True(savedHold);
    }

    [Fact]
    public async Task Multi_seat_hold_prefers_unknown_seats_over_taken_seats()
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
                    new CancellationReason
                    {
                        Code = "ConditionalCheckFailed",
                    },
                ],
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);

        var result = await store.TryHoldAsync("gig", ["A-1", "Z-9"]);

        Assert.Equal(HoldOutcome.UnknownSeats, result.Outcome);
        Assert.Equal(["Z-9"], result.FailedSeats);
    }

    [Fact]
    public async Task Sweep_skips_corrupt_items_and_continues_sweeping_valid_ones()
    {
        var freed = new List<string>();
        var logger = new RecordingLogger<DynamoDbSeatStore>();
        using var client = new StubDynamoClient
        {
            OnScan = _ => new ScanResponse
            {
                Items =
                [
                    new Dictionary<string, AttributeValue> { ["PK"] = new("EVENT#gig"), ["SK"] = new("SEAT#A-1") },
                    new Dictionary<string, AttributeValue> { ["PK"] = new("EVENT#gig"), ["SK"] = new("SEAT#A-2"), ["holdId"] = new("h2") },
                ],
            },
            OnUpdateItem = req =>
            {
                freed.Add(req.Key["SK"].S);
                return new UpdateItemResponse();
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock, log: logger);

        var reset = await store.SweepExpiredHoldsAsync();

        Assert.Equal(1, reset);
        Assert.Equal(["SEAT#A-2"], freed);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Single_seat_hold_frees_seat_with_none_token_when_hold_save_fails()
    {
        var updates = 0;
        using var client = new StubDynamoClient
        {
            OnUpdateItem = _ =>
            {
                updates++;
                return new UpdateItemResponse();
            },
            OnPutItem = _ => throw new InvalidOperationException("hold save failed"),
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);
        using var cts = new CancellationTokenSource();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryHoldAsync("gig", ["A-1"], cts.Token));

        Assert.Equal("hold save failed", ex.Message);
        Assert.Equal(2, updates);
        Assert.Equal(CancellationToken.None, client.LastUpdateToken);
    }

    [Fact]
    public async Task Single_seat_hold_logs_warning_and_rethrows_original_when_compensation_fails()
    {
        var updates = 0;
        var logger = new RecordingLogger<DynamoDbSeatStore>();
        using var client = new StubDynamoClient
        {
            OnUpdateItem = _ =>
            {
                updates++;
                if (updates == 2)
                {
                    throw new IOException("compensation failed");
                }
                return new UpdateItemResponse();
            },
            OnPutItem = _ => throw new InvalidOperationException("hold save failed"),
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock, log: logger);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.TryHoldAsync("gig", ["A-1"]));

        Assert.Equal("hold save failed", ex.Message);
        Assert.Equal(2, updates);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Exception is IOException);
    }

    [Fact]
    public void Four_parameter_constructor_remains_available_for_binary_compatibility()
    {
        var ctor = typeof(DynamoDbSeatStore).GetConstructor([
            typeof(IAmazonDynamoDB),
            typeof(string),
            typeof(TimeProvider),
            typeof(SeatHoldOptions),
        ]);

        Assert.NotNull(ctor);
        using var client = new StubDynamoClient();
        var store = Assert.IsType<DynamoDbSeatStore>(ctor.Invoke([client, "seathold", _clock, null]));
        Assert.NotNull(store);
    }

    [Fact]
    public async Task Oversized_or_empty_hold_id_returns_not_found_without_querying_hold_key()
    {
        var seenKeys = new List<string>();
        var existingOrder = new Order("ord-1", "used-key", "h1", "gig", ["A-1"], _clock.GetUtcNow());
        using var client = new StubDynamoClient
        {
            OnGetItem = req =>
            {
                var pk = req.Key["PK"].S;
                seenKeys.Add(pk);
                return pk == "ORDER#used-key"
                    ? new GetItemResponse { Item = Items.NewOrder(existingOrder) }
                    : new GetItemResponse();
            },
        };
        var store = new DynamoDbSeatStore(client, "seathold", _clock);
        var oversized = new string('x', 3000);

        Assert.Equal(ConfirmOutcome.HoldNotFound, (await store.ConfirmAsync(oversized, "fresh-key")).Outcome);
        Assert.Equal(ConfirmOutcome.HoldNotFound, (await store.ConfirmAsync("", "fresh-key")).Outcome);
        Assert.Equal(ConfirmOutcome.KeyReused, (await store.ConfirmAsync(oversized, "used-key")).Outcome);
        Assert.Equal(ReleaseOutcome.HoldNotFound, await store.ReleaseAsync(oversized));
        Assert.Equal(ReleaseOutcome.HoldNotFound, await store.ReleaseAsync(""));
        Assert.DoesNotContain(seenKeys, k => k.StartsWith(Items.HoldPrefix, StringComparison.Ordinal));
    }

    private static Dictionary<string, AttributeValue> MutateSeat(Action<Dictionary<string, AttributeValue>> mutate)
    {
        var item = Items.NewSeat("gig", "A-1");
        mutate(item);
        return item;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}
