using Amazon.DynamoDBv2.Model;

namespace SeatHold.DynamoDb;

/// <summary>
/// DynamoDB refuses a write that touches an item another transaction is busy
/// with. That is not a lost race, only bad timing, so we try again a few times.
/// </summary>
internal static class Conflicts
{
    private const int Attempts = 6;

    public static async Task<T> RetryAsync<T>(Func<Task<T>> write, Func<T> whenStillConflicting, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await write();
            }
            catch (Exception ex) when (IsConflict(ex))
            {
                if (attempt == Attempts)
                {
                    return whenStillConflicting();
                }
                // Jitter so a crowd of retries does not collide again in lockstep.
                await BackoffAsync(attempt, ct);
            }
        }
    }

    public static Task BackoffAsync(int attempt, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 20) * attempt), ct);

    public static bool HasConditionFailure(TransactionCanceledException ex) =>
        ex.CancellationReasons?.Any(r => r.Code == "ConditionalCheckFailed") == true;

    public static bool IsConflict(Exception ex) => ex switch
    {
        TransactionConflictException => true,
        TransactionCanceledException cancelled => !HasConditionFailure(cancelled) &&
            cancelled.CancellationReasons?.Any(r => r.Code == "TransactionConflict") == true,
        _ => false,
    };
}
