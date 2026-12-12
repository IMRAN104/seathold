using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using SeatHold.Api;
using SeatHold.Core;
using SeatHold.DynamoDb;

namespace SeatHold.Tests;

/// <summary>
/// The same contract against DynamoDB Local. Set SEATHOLD_DYNAMODB_URL
/// (for example http://localhost:8000) to run these; otherwise they skip.
/// Each test gets its own table so sweeps never see another test's seats.
/// </summary>
public sealed class DynamoDbSeatStoreTests : SeatStoreContract
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("SEATHOLD_DYNAMODB_URL");

    private AmazonDynamoDBClient? _client;
    private readonly string _table = "seathold-test-" + Guid.NewGuid().ToString("N")[..12];

    public override ValueTask InitializeAsync()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Url), "SEATHOLD_DYNAMODB_URL is not set, no DynamoDB Local to test against");
        return base.InitializeAsync();
    }

    protected override async Task<ISeatStore> CreateStoreAsync(TimeProvider clock, SeatHoldOptions options)
    {
        // Same client the API builds for DynamoDB Local, extra retries included.
        _client ??= StoreSetup.LocalClient(Url!, "us-east-1");
        await TableSetup.EnsureTableAsync(_client, _table);
        return new DynamoDbSeatStore(_client, _table, clock, options);
    }

    [Fact]
    public async Task Release_that_keeps_conflicting_leaves_the_hold_to_retry()
    {
        var eventId = await SeedAsync(1, 4);
        var hold = await HoldAsync(eventId, "A-1", "A-2");
        using var client = new ConflictingClient(Url!);
        var store = new DynamoDbSeatStore(client, _table, Clock, new SeatHoldOptions { HoldDuration = HoldFor });

        await Assert.ThrowsAsync<SeatStoreBusyException>(() => store.ReleaseAsync(hold.HoldId));
        Assert.Equal(SeatStatus.Held, (await SeatAsync(eventId, "A-1")).Status);

        client.Conflict = false;
        Assert.Equal(ReleaseOutcome.Released, await store.ReleaseAsync(hold.HoldId));
        Assert.All(await Store.GetSeatMapAsync(eventId), s => Assert.Equal(SeatStatus.Available, s.Status));
    }

    [Fact]
    public async Task Hold_that_keeps_conflicting_names_only_the_contended_seat()
    {
        var eventId = await SeedAsync(1, 4);
        using var client = new ConflictingClient(Url!) { ConflictsOn = item => item.Update?.Key["SK"].S == "SEAT#A-2" };
        var store = new DynamoDbSeatStore(client, _table, Clock, new SeatHoldOptions { HoldDuration = HoldFor });

        var result = await store.TryHoldAsync(eventId, ["A-1", "A-2", "A-3"]);

        Assert.Equal(HoldOutcome.SeatsTaken, result.Outcome);
        Assert.Equal(["A-2"], result.FailedSeats);
    }

    /// <summary>Answers every transaction with a conflict while Conflict is set.</summary>
    private sealed class ConflictingClient(string url) : AmazonDynamoDBClient(
        new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig { ServiceURL = url, AuthenticationRegion = "us-east-1" })
    {
        public bool Conflict { get; set; } = true;

        // Which items the cancellation reasons blame. All of them by default.
        public Func<TransactWriteItem, bool> ConflictsOn { get; init; } = _ => true;

        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
            TransactWriteItemsRequest request, CancellationToken cancellationToken = default) =>
            Conflict
                ? throw new TransactionCanceledException("conflict")
                {
                    CancellationReasons = request.TransactItems
                        .Select(item => new CancellationReason { Code = ConflictsOn(item) ? "TransactionConflict" : "None" })
                        .ToList(),
                }
                : base.TransactWriteItemsAsync(request, cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (_client is not null)
            {
                try
                {
                    await _client.DeleteTableAsync(_table);
                }
                catch (ResourceNotFoundException)
                {
                }
                finally
                {
                    _client.Dispose();
                }
            }
        }
        finally
        {
            await base.DisposeAsync();
        }
    }
}
