namespace SeatHold.Core;

/// <summary>
/// DynamoDB keeps times as epoch milliseconds. Both stores read the clock
/// through here, so no time they compare or hand back carries precision the
/// table would drop.
/// </summary>
public static class StoreTime
{
    public static DateTimeOffset Now(TimeProvider clock) => ToMillisecond(clock.GetUtcNow());

    public static DateTimeOffset ToMillisecond(DateTimeOffset at) =>
        DateTimeOffset.FromUnixTimeMilliseconds(at.ToUnixTimeMilliseconds());
}
