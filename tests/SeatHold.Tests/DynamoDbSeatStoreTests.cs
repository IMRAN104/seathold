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

    /// <summary>Answers every transaction with a conflict while Conflict is set.</summary>
    private sealed class ConflictingClient(string url) : AmazonDynamoDBClient(
        new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig { ServiceURL = url, AuthenticationRegion = "us-east-1" })
    {
        public bool Conflict { get; set; } = true;

        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
            TransactWriteItemsRequest request, CancellationToken cancellationToken = default) =>
            Conflict
                ? throw new TransactionCanceledException("conflict")
                {
                    CancellationReasons = request.TransactItems.Select(_ => new CancellationReason { Code = "TransactionConflict" }).ToList(),
                }
                : base.TransactWriteItemsAsync(request, cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DeleteTableAsync(_table);
            _client.Dispose();
        }
        await base.DisposeAsync();
    }
}
