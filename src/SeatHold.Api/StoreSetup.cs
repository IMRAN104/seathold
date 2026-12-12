using Amazon.DynamoDBv2;
using Amazon.Runtime;
using SeatHold.Core;
using SeatHold.DynamoDb;
using SeatHold.InMemory;

namespace SeatHold.Api;

public sealed class StoreSettings
{
    // "InMemory" or "DynamoDb".
    public string Store { get; set; } = "InMemory";

    public int HoldSeconds { get; set; } = 300;

    public int SweepSeconds { get; set; } = 30;

    public int MaxSeatsPerHold { get; set; } = 10;

    public DynamoSettings DynamoDb { get; set; } = new();
}

public sealed class DynamoSettings
{
    public string TableName { get; set; } = "seathold";

    // Set for DynamoDB Local. Leave empty to use the normal AWS endpoint
    // resolution and credentials chain.
    public string? ServiceUrl { get; set; }

    public string Region { get; set; } = "us-east-1";

    public bool CreateTable { get; set; }
}

public static class StoreSetup
{
    // Confirm writes every seat, the hold row and the order row in one
    // transaction, and DynamoDB allows 100 items per transaction.
    public const int MaxSeatsLimit = 98;

    public static StoreSettings AddSeatStore(this IServiceCollection services, IConfiguration config)
    {
        var settings = config.GetSection("SeatHold").Get<StoreSettings>() ?? new StoreSettings();
        Check(settings);
        var options = new SeatHoldOptions
        {
            HoldDuration = TimeSpan.FromSeconds(settings.HoldSeconds),
            MaxSeatsPerHold = settings.MaxSeatsPerHold,
        };

        services.AddSingleton(settings);
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);

        switch (settings.Store.ToLowerInvariant())
        {
            case "inmemory":
                services.AddSingleton<ISeatStore>(sp => new InMemorySeatStore(sp.GetRequiredService<TimeProvider>(), options));
                break;

            case "dynamodb":
                services.AddSingleton<IAmazonDynamoDB>(_ => CreateClient(settings.DynamoDb));
                services.AddSingleton<ISeatStore>(sp => new DynamoDbSeatStore(
                    sp.GetRequiredService<IAmazonDynamoDB>(),
                    settings.DynamoDb.TableName,
                    sp.GetRequiredService<TimeProvider>(),
                    options));
                break;

            default:
                throw new InvalidOperationException(
                    $"SeatHold:Store is '{settings.Store}', expected InMemory or DynamoDb");
        }

        services.AddHostedService<ExpiredHoldSweeper>();
        return settings;
    }

    public static async Task PrepareStoreAsync(this WebApplication app, StoreSettings settings, CancellationToken ct = default)
    {
        if (settings.Store.Equals("dynamodb", StringComparison.OrdinalIgnoreCase) && settings.DynamoDb.CreateTable)
        {
            var db = app.Services.GetRequiredService<IAmazonDynamoDB>();
            await TableSetup.EnsureTableAsync(db, settings.DynamoDb.TableName, ct);
            app.Logger.LogInformation("Table {Table} is ready", settings.DynamoDb.TableName);
        }
        app.Logger.LogInformation("Using the {Store} seat store, holds last {Seconds}s", settings.Store, settings.HoldSeconds);
    }

    private static void Check(StoreSettings settings)
    {
        if (settings.HoldSeconds < 1)
        {
            throw new InvalidOperationException($"SeatHold:HoldSeconds is {settings.HoldSeconds}, it has to be at least 1");
        }
        if (settings.SweepSeconds < 1)
        {
            throw new InvalidOperationException($"SeatHold:SweepSeconds is {settings.SweepSeconds}, it has to be at least 1");
        }
        if (settings.MaxSeatsPerHold is < 1 or > MaxSeatsLimit)
        {
            throw new InvalidOperationException(
                $"SeatHold:MaxSeatsPerHold is {settings.MaxSeatsPerHold}, it has to be 1 to {MaxSeatsLimit}");
        }
    }

    private static AmazonDynamoDBClient CreateClient(DynamoSettings settings)
    {
        if (string.IsNullOrEmpty(settings.ServiceUrl))
        {
            return new AmazonDynamoDBClient(Amazon.RegionEndpoint.GetBySystemName(settings.Region));
        }

        // DynamoDB Local accepts any credentials, it just needs some. It also
        // answers heavy transaction contention with a 500 "timed out waiting
        // for a lock" that real DynamoDB does not send, so give the SDK more
        // retries than its default 3. The tests use the same client settings.
        return LocalClient(settings.ServiceUrl, settings.Region);
    }

    public static AmazonDynamoDBClient LocalClient(string serviceUrl, string region) =>
        new(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = serviceUrl, AuthenticationRegion = region, MaxErrorRetry = 10 });
}
