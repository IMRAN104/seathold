using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Time.Testing;
using SeatHold.DynamoDb;

namespace SeatHold.Tests;

public sealed class TableSetupTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Creates_missing_table_waits_for_active_and_enables_ttl()
    {
        var describes = 0;
        var created = false;
        var ttlUpdated = false;
        using var db = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                describes++;
                if (describes == 1)
                {
                    throw new ResourceNotFoundException("missing");
                }
                var status = describes == 2 ? TableStatus.CREATING : TableStatus.ACTIVE;
                return Task.FromResult(new DescribeTableResponse
                {
                    Table = new TableDescription { TableStatus = status },
                });
            },
            OnCreateTable = (req, _) =>
            {
                created = req.TableName == "seathold";
                return Task.FromResult(new CreateTableResponse());
            },
            OnDescribeTtl = (_, _) => Task.FromResult(new DescribeTimeToLiveResponse
            {
                TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = TimeToLiveStatus.DISABLED },
            }),
            OnUpdateTtl = (req, _) =>
            {
                ttlUpdated = req.TimeToLiveSpecification.AttributeName == "ttl" && req.TimeToLiveSpecification.Enabled == true;
                return Task.FromResult(new UpdateTimeToLiveResponse());
            },
        };

        await TableSetup.EnsureTableAsync(db, "seathold", _clock, TimeSpan.FromSeconds(10), TimeSpan.Zero);

        Assert.True(created);
        Assert.Equal(3, describes);
        Assert.True(ttlUpdated);
    }

    [Fact]
    public async Task Tolerates_resource_in_use_race_on_create()
    {
        var describes = 0;
        using var db = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                describes++;
                if (describes == 1)
                {
                    throw new ResourceNotFoundException("missing");
                }
                return Task.FromResult(new DescribeTableResponse
                {
                    Table = new TableDescription { TableStatus = TableStatus.ACTIVE },
                });
            },
            OnCreateTable = (_, _) => throw new ResourceInUseException("already creating"),
            OnDescribeTtl = (_, _) => Task.FromResult(new DescribeTimeToLiveResponse
            {
                TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = TimeToLiveStatus.ENABLED },
            }),
        };

        await TableSetup.EnsureTableAsync(db, "seathold", _clock, TimeSpan.FromSeconds(10), TimeSpan.Zero);

        Assert.Equal(2, describes);
    }

    [Fact]
    public async Task Retries_unreachable_endpoint_until_available_then_gives_up_past_patience()
    {
        var attempts = 0;
        using var recovers = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                attempts++;
                if (attempts == 1)
                {
                    _clock.Advance(TimeSpan.FromSeconds(1));
                    throw new HttpRequestException("connection refused");
                }
                return Task.FromResult(new DescribeTableResponse
                {
                    Table = new TableDescription { TableStatus = TableStatus.ACTIVE },
                });
            },
            OnDescribeTtl = (_, _) => Task.FromResult(new DescribeTimeToLiveResponse
            {
                TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = TimeToLiveStatus.ENABLED },
            }),
        };

        await TableSetup.EnsureTableAsync(recovers, "seathold", _clock, TimeSpan.FromSeconds(5), TimeSpan.Zero);
        Assert.Equal(3, attempts);

        using var down = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                _clock.Advance(TimeSpan.FromSeconds(6));
                throw new HttpRequestException("still down");
            },
        };

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            TableSetup.EnsureTableAsync(down, "seathold", _clock, TimeSpan.FromSeconds(5), TimeSpan.Zero));
    }

    [Fact]
    public async Task Throws_timeout_when_table_stays_creating_past_patience()
    {
        using var db = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                _clock.Advance(TimeSpan.FromSeconds(6));
                return Task.FromResult(new DescribeTableResponse
                {
                    Table = new TableDescription { TableStatus = TableStatus.CREATING },
                });
            },
        };

        await Assert.ThrowsAsync<TimeoutException>(() =>
            TableSetup.EnsureTableAsync(db, "seathold", _clock, TimeSpan.FromSeconds(5), TimeSpan.Zero));
    }

    [Fact]
    public async Task Ignores_ttl_validation_race_when_ttl_is_now_enabling_and_rethrows_otherwise()
    {
        var ttlChecks = 0;
        using var raced = new StubDynamoClient
        {
            OnDescribeTable = (_, _) => Task.FromResult(new DescribeTableResponse
            {
                Table = new TableDescription { TableStatus = TableStatus.ACTIVE },
            }),
            OnDescribeTtl = (_, _) =>
            {
                ttlChecks++;
                var status = ttlChecks == 1 ? TimeToLiveStatus.DISABLED : TimeToLiveStatus.ENABLING;
                return Task.FromResult(new DescribeTimeToLiveResponse
                {
                    TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = status },
                });
            },
            OnUpdateTtl = (_, _) => throw new AmazonDynamoDBException("already enabling") { ErrorCode = "ValidationException" },
        };

        await TableSetup.EnsureTableAsync(raced, "seathold", _clock, TimeSpan.FromSeconds(5), TimeSpan.Zero);
        Assert.Equal(2, ttlChecks);

        using var realValidationError = new StubDynamoClient
        {
            OnDescribeTable = (_, _) => Task.FromResult(new DescribeTableResponse
            {
                Table = new TableDescription { TableStatus = TableStatus.ACTIVE },
            }),
            OnDescribeTtl = (_, _) => Task.FromResult(new DescribeTimeToLiveResponse
            {
                TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = TimeToLiveStatus.DISABLED },
            }),
            OnUpdateTtl = (_, _) => throw new AmazonDynamoDBException("bad attribute") { ErrorCode = "ValidationException" },
        };

        await Assert.ThrowsAsync<AmazonDynamoDBException>(() =>
            TableSetup.EnsureTableAsync(realValidationError, "seathold", _clock, TimeSpan.FromSeconds(5), TimeSpan.Zero));
    }

    [Fact]
    public async Task Public_overloads_accept_default_cancellation_token_without_ambiguity()
    {
        var describes = 0;
        using var db = new StubDynamoClient
        {
            OnDescribeTable = (_, _) =>
            {
                describes++;
                return Task.FromResult(new DescribeTableResponse
                {
                    Table = new TableDescription { TableStatus = TableStatus.ACTIVE },
                });
            },
            OnDescribeTtl = (_, _) => Task.FromResult(new DescribeTimeToLiveResponse
            {
                TimeToLiveDescription = new TimeToLiveDescription { TimeToLiveStatus = TimeToLiveStatus.ENABLED },
            }),
        };

        await TableSetup.EnsureTableAsync(db, "seathold", default);
        await TableSetup.EnsureTableAsync(db, "seathold", _clock, default);

        Assert.Equal(4, describes);
    }
}
