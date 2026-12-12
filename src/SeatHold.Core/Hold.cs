namespace SeatHold.Core;

public enum HoldState
{
    Active,
    Confirmed,
}

public sealed record Hold(
    string HoldId,
    string EventId,
    IReadOnlyList<string> SeatIds,
    DateTimeOffset ExpiresAt,
    HoldState State = HoldState.Active,
    string? IdempotencyKey = null)
{
    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt < now;

    public static string NewId() => Guid.NewGuid().ToString("N");

    public static Hold Create(string eventId, IReadOnlyList<string> seatIds, DateTimeOffset now, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(seatIds);
        return new(NewId(), eventId, Array.AsReadOnly(seatIds.ToArray()), StoreTime.ToMillisecond(now + duration));
    }
}

public sealed record Order(
    string OrderId,
    string IdempotencyKey,
    string HoldId,
    string EventId,
    IReadOnlyList<string> SeatIds,
    DateTimeOffset ConfirmedAt)
{
    public static string NewId() => Guid.NewGuid().ToString("N");
}
