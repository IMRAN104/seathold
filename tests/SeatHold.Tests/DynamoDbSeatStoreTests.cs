using Amazon.DynamoDBv2;
using Amazon.Runtime;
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
        // DynamoDB Local answers heavy transaction contention with a 500 "timed
        // out waiting for a lock" that real DynamoDB would not send, so give
        // the SDK more room to retry. Our transactions carry a client request
        // token, which keeps those retries idempotent.
        _client = new AmazonDynamoDBClient(
            new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = Url, AuthenticationRegion = "us-east-1", MaxErrorRetry = 10 });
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
