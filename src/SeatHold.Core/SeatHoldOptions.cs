namespace SeatHold.Core;

public sealed class SeatHoldOptions
{
    public TimeSpan HoldDuration { get; set; } = TimeSpan.FromMinutes(5);

    // DynamoDB transactions allow 100 items. A hold uses one per seat plus the
    // hold record, and nobody buys 99 seats in a flash sale anyway.
    public int MaxSeatsPerHold { get; set; } = 10;
}
