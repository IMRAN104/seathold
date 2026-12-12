namespace SeatHold.Core;

public sealed class SeatHoldOptions
{
    // DynamoDB transactions allow 100 items. Confirm writes every seat plus
    // the hold and order rows, so the maximum is 98.
    public const int MaxSeatsLimit = 98;

    public TimeSpan HoldDuration { get; set; } = TimeSpan.FromMinutes(5);

    // Default 10 for flash sales, capped at MaxSeatsLimit.
    public int MaxSeatsPerHold { get; set; } = 10;
}
