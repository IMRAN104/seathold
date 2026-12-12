namespace SeatHold.Core;

public enum SeatStatus
{
    Available,
    Held,
    Sold,
}

/// <summary>
/// One seat as the store sees it. HoldId and HoldExpiresAt are only set while
/// the seat is held, and HoldId stays on a sold seat so you can trace the sale.
/// </summary>
public sealed record Seat(
    string EventId,
    string SeatId,
    SeatStatus Status,
    string? HoldId,
    DateTimeOffset? HoldExpiresAt,
    long Version)
{
    // A hold is live up to and including its expiry instant, and claimable
    // strictly after it. Same boundary as the DynamoDB condition expressions.
    public bool IsHeldAt(DateTimeOffset now) =>
        Status == SeatStatus.Held && HoldExpiresAt is { } expires && expires >= now;

    public bool IsClaimableAt(DateTimeOffset now) =>
        Status == SeatStatus.Available || IsLapsedAt(now);

    /// <summary>
    /// What a buyer should see right now: a lapsed hold shows as available
    /// even if nothing has written the seat back yet.
    /// </summary>
    public Seat AsSeenAt(DateTimeOffset now) =>
        IsLapsedAt(now)
            ? this with { Status = SeatStatus.Available, HoldId = null, HoldExpiresAt = null }
            : this;

    private bool IsLapsedAt(DateTimeOffset now) =>
        Status == SeatStatus.Held && HoldExpiresAt is { } expires && expires < now;
}
