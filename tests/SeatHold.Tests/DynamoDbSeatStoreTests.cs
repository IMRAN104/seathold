using Amazon.DynamoDBv2;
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
