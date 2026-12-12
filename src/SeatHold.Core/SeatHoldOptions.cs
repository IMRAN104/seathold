namespace SeatHold.Core;

public sealed class SeatHoldOptions
{
    public TimeSpan HoldDuration { get; set; } = TimeSpan.FromMinutes(5);

    // DynamoDB transactions allow 100 items. Confirm writes every seat plus
    // the hold and order rows, so the maximum is 98 (default 10 for flash sales).
    public int MaxSeatsPerHold { get; set; } = 10;
}
