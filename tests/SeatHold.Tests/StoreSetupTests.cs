using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SeatHold.Api;

namespace SeatHold.Tests;

public sealed class StoreSetupTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void Max_seats_outside_1_to_98_stops_startup(int maxSeats)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:MaxSeatsPerHold"] = maxSeats.ToString() }));
        Assert.Contains("MaxSeatsPerHold", error.Message);
    }

    [Fact]
    public void Max_seats_of_98_is_accepted() =>
        Assert.Equal(98, AddStore(new() { ["SeatHold:MaxSeatsPerHold"] = "98" }).MaxSeatsPerHold);

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Hold_seconds_below_1_stops_startup(int seconds)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:HoldSeconds"] = seconds.ToString() }));
        Assert.Contains("HoldSeconds", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Sweep_seconds_below_1_stops_startup(int seconds)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:SweepSeconds"] = seconds.ToString() }));
        Assert.Contains("SweepSeconds", error.Message);
    }

    [Fact]
    public void Unknown_store_name_stops_startup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:Store"] = "Redis" }));
        Assert.Contains("SeatHold:Store", error.Message);
    }

    [Fact]
    public void Minimum_valid_startup_boundaries_are_accepted()
    {
        var settings = AddStore(new()
        {
            ["SeatHold:HoldSeconds"] = "1",
            ["SeatHold:SweepSeconds"] = "1",
            ["SeatHold:MaxSeatsPerHold"] = "1",
        });

        Assert.Equal(1, settings.HoldSeconds);
        Assert.Equal(1, settings.SweepSeconds);
        Assert.Equal(1, settings.MaxSeatsPerHold);
    }

    [Theory]
    [InlineData("   ", "us-east-1", null, "TableName")]
    [InlineData("seathold", "   ", null, "Region")]
    [InlineData("seathold", "us-east-1", "not-a-uri", "ServiceUrl")]
    [InlineData("seathold", "us-east-1", "ftp://localhost:8000", "ServiceUrl")]
    public void Bad_dynamodb_settings_stop_startup(string tableName, string region, string? serviceUrl, string expectedField)
    {
        var values = new Dictionary<string, string?>
        {
            ["SeatHold:Store"] = "DynamoDb",
            ["SeatHold:DynamoDb:TableName"] = tableName,
            ["SeatHold:DynamoDb:Region"] = region,
            ["SeatHold:DynamoDb:ServiceUrl"] = serviceUrl,
        };

        var error = Assert.Throws<InvalidOperationException>(() => AddStore(values));
        Assert.Contains(expectedField, error.Message);
    }

    [Fact]
    public async Task Table_preparation_runs_after_lifetime_registration_and_before_server_starts()
    {
        var events = new List<string>();
        using var db = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                events.Add("describe");
                return Task.FromResult(new DescribeTableResponse
                {
                    Table = new TableDescription { TableStatus = TableStatus.ACTIVE },
                });
            },
            OnDescribeTtl = (_, _) =>
            {
                events.Add("ttl");
                return Task.FromResult(new DescribeTimeToLiveResponse
                {
                    TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = TimeToLiveStatus.ENABLED },
                });
            },
        };
        await using var app = BuildDynamoApp(db,
            onLifetime: () => events.Add("lifetime"),
            onServerStart: () => events.Add("server"));

        await app.StartAsync();
        await app.StopAsync();

        Assert.Equal(["lifetime", "describe", "describe", "ttl", "server"], events);
    }

    [Fact]
    public async Task Host_shutdown_cancels_table_preparation_before_server_starts()
    {
        var enteredPrepare = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverStarted = false;
        using var db = new StubDynamoClient
        {
            OnDescribeTable = async (_, ct) =>
            {
                enteredPrepare.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new DescribeTableResponse();
            },
        };
        await using var app = BuildDynamoApp(db, onServerStart: () => serverStarted = true);

        var startTask = app.StartAsync();
        await enteredPrepare.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(serverStarted);

        app.Lifetime.StopApplication();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(serverStarted);
    }

    [Fact]
    public void Null_json_store_name_stops_startup_without_null_reference()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"SeatHold":{"Store":null}}"""));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddSeatStore(config));
        Assert.Contains("SeatHold:Store", error.Message);
    }

    [Fact]
    public void Null_json_dynamodb_section_falls_back_to_defaults()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""{"SeatHold":{"Store":"DynamoDb","DynamoDb":null}}"""));
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var settings = new ServiceCollection().AddSeatStore(config);

        Assert.NotNull(settings.DynamoDb);
        Assert.Equal("seathold", settings.DynamoDb.TableName);
    }

    [Fact]
    public async Task Create_table_false_skips_table_preparation()
    {
        var serverStarted = false;
        using var db = new StubDynamoClient();
        await using var app = BuildDynamoApp(db, createTable: false, onServerStart: () => serverStarted = true);

        await app.StartAsync();
        await app.StopAsync();

        Assert.True(serverStarted);
    }

    private static WebApplication BuildDynamoApp(
        IAmazonDynamoDB db, bool createTable = true, Action? onLifetime = null, Action? onServerStart = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SeatHold:Store"] = "DynamoDb",
            ["SeatHold:DynamoDb:TableName"] = "seathold",
            ["SeatHold:DynamoDb:CreateTable"] = createTable ? "true" : "false",
            ["SeatHold:DynamoDb:ServiceUrl"] = "http://localhost:1",
        });
        builder.Services.AddSeatStore(builder.Configuration);
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<IHostLifetime>(new StubHostLifetime(onLifetime));
        builder.Services.AddSingleton<IServer>(new StubServer(onServerStart));
        return builder.Build();
    }

    private static StoreSettings AddStore(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        return new ServiceCollection().AddSeatStore(config);
    }

    private sealed class StubHostLifetime(Action? onWaitForStart) : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken)
        {
            onWaitForStart?.Invoke();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubServer(Action? onStart) : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull
        {
            onStart?.Invoke();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
