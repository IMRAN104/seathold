using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace SeatHold.DynamoDb;

/// <summary>
/// Creates the table for local runs. In a real account the table belongs in
/// infrastructure code; the API only calls this when told to.
/// </summary>
public static class TableSetup
{
    public static async Task EnsureTableAsync(IAmazonDynamoDB db, string tableName, CancellationToken ct = default)
    {
        try
        {
            await db.DescribeTableAsync(tableName, ct);
            return;
        }
        catch (ResourceNotFoundException)
        {
        }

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

        for (var i = 0; i < 60; i++)
        {
            var table = await db.DescribeTableAsync(tableName, ct);
            if (table.Table.TableStatus == TableStatus.ACTIVE)
            {
                break;
            }
            await Task.Delay(500, ct);
        }

        // TTL only tidies up old hold rows. Nothing depends on when it runs.
        await db.UpdateTimeToLiveAsync(new UpdateTimeToLiveRequest
        {
            TableName = tableName,
            TimeToLiveSpecification = new TimeToLiveSpecification { AttributeName = "ttl", Enabled = true },
        }, ct);
    }
}
