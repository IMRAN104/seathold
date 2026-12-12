namespace SeatHold.Core;

public sealed class SeatHoldOptions
{
    // DynamoDB transactions allow 100 items. Confirm writes every seat plus
    // the hold and order rows, so the maximum is 98.
    public const int MaxSeatsLimit = 98;

    public TimeSpan HoldDuration { get; set; } = TimeSpan.FromMinutes(5);

    // Default 10 for flash sales, capped at MaxSeatsLimit.
    public int MaxSeatsPerHold { get; set; } = 10;

    public static SeatHoldOptions ValidateAndCopy(SeatHoldOptions? options, string paramName = "options")
    {
        var resolved = options ?? new SeatHoldOptions();
        if (resolved.HoldDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, resolved.HoldDuration, "HoldDuration must be positive.");
        }
        if (resolved.MaxSeatsPerHold is < 1 or > MaxSeatsLimit)
        {
            throw new ArgumentOutOfRangeException(
                paramName, resolved.MaxSeatsPerHold, $"MaxSeatsPerHold must be 1 to {MaxSeatsLimit}.");
        }
        return new SeatHoldOptions
        {
            HoldDuration = resolved.HoldDuration,
            MaxSeatsPerHold = resolved.MaxSeatsPerHold,
        };
    }
}
