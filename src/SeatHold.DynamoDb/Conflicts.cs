using Amazon.DynamoDBv2.Model;

namespace SeatHold.DynamoDb;

/// <summary>
/// DynamoDB refuses a write that touches an item another transaction is busy
/// with. That is not a lost race, only bad timing, so we try again a few times.
/// </summary>
internal static class Conflicts
{
    public const string ConditionalCheckFailed = "ConditionalCheckFailed";
    public const string TransactionConflict = "TransactionConflict";

    private const int Attempts = 6;

    public static async Task<T> RetryAsync<T>(Func<Task<T>> write, Func<Exception, T> whenStillConflicting, CancellationToken ct)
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
                    return whenStillConflicting(ex);
                }
                // Jitter so a crowd of retries does not collide again in lockstep.
                await BackoffAsync(attempt, ct);
            }
        }
    }

    public static Task BackoffAsync(int attempt, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 20) * attempt), ct);

    /// <summary>
    /// The seats a conflict was about. A cancelled transaction says which of
    /// its items conflicted; anything else is taken to cover every seat.
    /// </summary>
    public static IReadOnlyList<string> SeatsIn(Exception conflict, IReadOnlyList<string> seatIds)
    {
        var contended = conflict is TransactionCanceledException cancelled
            ? seatIds.Where((_, i) => ReasonAt(cancelled, i)?.Code == TransactionConflict).ToList()
            : [];
        return contended.Count > 0 ? contended : seatIds;
    }

    public static CancellationReason? ReasonAt(TransactionCanceledException ex, int index) =>
        ex.CancellationReasons is { } reasons && (uint)index < (uint)reasons.Count
            ? reasons[index]
            : null;

    public static bool HasConditionFailure(TransactionCanceledException ex) =>
        ex.CancellationReasons?.Any(r => r.Code == ConditionalCheckFailed) == true;

    public static bool IsConflict(Exception ex) => ex switch
    {
        TransactionConflictException => true,
        TransactionCanceledException cancelled => !HasConditionFailure(cancelled) &&
            cancelled.CancellationReasons?.Any(r => r.Code == TransactionConflict) == true,
        _ => false,
    };
}
