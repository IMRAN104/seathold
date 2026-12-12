using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;

namespace SeatHold.Tests;

internal sealed class StubDynamoClient() : AmazonDynamoDBClient(
    new BasicAWSCredentials("local", "local"),
    new AmazonDynamoDBConfig { ServiceURL = "http://localhost:1", AuthenticationRegion = "us-east-1" })
{
    public Func<GetItemRequest, GetItemResponse>? OnGetItem { get; init; }

    public Func<PutItemRequest, PutItemResponse>? OnPutItem { get; init; }

    public Func<UpdateItemRequest, UpdateItemResponse>? OnUpdateItem { get; init; }

    public Func<QueryRequest, QueryResponse>? OnQuery { get; init; }

    public Func<ScanRequest, ScanResponse>? OnScan { get; init; }

    public Func<TransactWriteItemsRequest, TransactWriteItemsResponse>? OnTransactWrite { get; init; }

    public Func<string, CancellationToken, Task<DescribeTableResponse>>? OnDescribeTable { get; init; }

    public Func<CreateTableRequest, CancellationToken, Task<CreateTableResponse>>? OnCreateTable { get; init; }

    public Func<DescribeTimeToLiveRequest, CancellationToken, Task<DescribeTimeToLiveResponse>>? OnDescribeTtl { get; init; }

    public Func<UpdateTimeToLiveRequest, CancellationToken, Task<UpdateTimeToLiveResponse>>? OnUpdateTtl { get; init; }

    public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult((OnGetItem ?? throw new InvalidOperationException("unexpected GetItemAsync"))(request));

    public override Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult((OnPutItem ?? throw new InvalidOperationException("unexpected PutItemAsync"))(request));

    public CancellationToken LastUpdateToken { get; private set; }

    public override Task<UpdateItemResponse> UpdateItemAsync(UpdateItemRequest request, CancellationToken cancellationToken = default)
    {
        LastUpdateToken = cancellationToken;
        return Task.FromResult((OnUpdateItem ?? throw new InvalidOperationException("unexpected UpdateItemAsync"))(request));
    }

    public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult((OnQuery ?? throw new InvalidOperationException("unexpected QueryAsync"))(request));

    public override Task<ScanResponse> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult((OnScan ?? throw new InvalidOperationException("unexpected ScanAsync"))(request));

    public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
        TransactWriteItemsRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult((OnTransactWrite ?? throw new InvalidOperationException("unexpected TransactWriteItemsAsync"))(request));

    public override Task<DescribeTableResponse> DescribeTableAsync(string tableName, CancellationToken cancellationToken = default) =>
        (OnDescribeTable ?? throw new InvalidOperationException("unexpected DescribeTableAsync"))(tableName, cancellationToken);

    public override Task<CreateTableResponse> CreateTableAsync(
        CreateTableRequest request, CancellationToken cancellationToken = default) =>
        (OnCreateTable ?? throw new InvalidOperationException("unexpected CreateTableAsync"))(request, cancellationToken);

    public override Task<DescribeTimeToLiveResponse> DescribeTimeToLiveAsync(
        DescribeTimeToLiveRequest request, CancellationToken cancellationToken = default) =>
        (OnDescribeTtl ?? throw new InvalidOperationException("unexpected DescribeTimeToLiveAsync"))(request, cancellationToken);

    public override Task<UpdateTimeToLiveResponse> UpdateTimeToLiveAsync(
        UpdateTimeToLiveRequest request, CancellationToken cancellationToken = default) =>
        (OnUpdateTtl ?? throw new InvalidOperationException("unexpected UpdateTimeToLiveAsync"))(request, cancellationToken);
}
