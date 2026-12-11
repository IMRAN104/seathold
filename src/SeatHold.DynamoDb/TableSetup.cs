using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace SeatHold.DynamoDb;

/// <summary>
/// Creates the table for local runs. In a real account the table belongs in
/// infrastructure code; the API only calls this when told to.
/// </summary>
public static class TableSetup
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(500);

    public static async Task EnsureTableAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct = default)
    {
        var giveUpAt = DateTime.UtcNow + Patience;

        if (!await ExistsAsync(db, tableName, giveUpAt, ct))
        {
            await CreateAsync(db, tableName, ct);
        }

        while (true)
        {
            var table = await db.DescribeTableAsync(tableName, ct);
            if (table.Table.TableStatus == TableStatus.ACTIVE)
            {
                break;
            }
            if (DateTime.UtcNow > giveUpAt)
            {
                throw new TimeoutException($"table {tableName} is still {table.Table.TableStatus} after {Patience.TotalSeconds:F0}s");
            }
            await Task.Delay(Poll, ct);
        }

        await EnableTtlAsync(db, tableName, ct);
    }

    // DynamoDB Local is a JVM and can take a few seconds to listen, so a
    // refused connection at startup means "wait", not "fail".
    private static async Task<bool> ExistsAsync(IAmazonDynamoDB db, string tableName, DateTime giveUpAt, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await db.DescribeTableAsync(tableName, ct);
                return true;
            }
            catch (ResourceNotFoundException)
            {
                return false;
            }
            catch (Exception ex) when (IsUnreachable(ex) && DateTime.UtcNow < giveUpAt)
            {
                await Task.Delay(Poll, ct);
            }
        }
    }

    private static async Task CreateAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct)
    {
        try
        {
            await db.CreateTableAsync(new CreateTableRequest
            {
                TableName = tableName,
                BillingMode = BillingMode.PAY_PER_REQUEST,
                AttributeDefinitions =
                [
                    new AttributeDefinition("PK", ScalarAttributeType.S),
                    new AttributeDefinition("SK", ScalarAttributeType.S),
                ],
                KeySchema =
                [
                    new KeySchemaElement("PK", KeyType.HASH),
                    new KeySchemaElement("SK", KeyType.RANGE),
                ],
            }, ct);
        }
        catch (ResourceInUseException)
        {
            // Another instance created it a moment ago.
        }
    }

    // TTL only tidies up old hold rows. Nothing depends on when it runs.
    private static async Task EnableTtlAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct)
    {
        if (await TtlIsOnAsync(db, tableName, ct))
        {
            return;
        }
        try
        {
            await db.UpdateTimeToLiveAsync(new UpdateTimeToLiveRequest
            {
                TableName = tableName,
                TimeToLiveSpecification = new TimeToLiveSpecification { AttributeName = "ttl", Enabled = true },
            }, ct);
        }
        catch (AmazonDynamoDBException ex) when (ex.ErrorCode == "ValidationException")
        {
            // Real DynamoDB refuses to enable TTL twice. Fine if another
            // instance just did it; anything else is a real error.
            if (!await TtlIsOnAsync(db, tableName, ct))
            {
                throw;
            }
        }
    }

    private static async Task<bool> TtlIsOnAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct)
    {
        var ttl = await db.DescribeTimeToLiveAsync(new DescribeTimeToLiveRequest { TableName = tableName }, ct);
        var status = ttl.TimeToLiveDescription?.TimeToLiveStatus;
        return status == TimeToLiveStatus.ENABLED || status == TimeToLiveStatus.ENABLING;
    }

    private static bool IsUnreachable(Exception ex) =>
        ex is HttpRequestException || ex.InnerException is HttpRequestException or System.Net.Sockets.SocketException;
}
