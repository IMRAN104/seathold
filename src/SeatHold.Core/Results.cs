namespace SeatHold.Core;

public enum HoldOutcome
{
    Held,

    // Someone else holds or bought at least one of the seats. Normal under load.
    SeatsTaken,

    // At least one seat id does not exist for this event.
    UnknownSeats,
}

public sealed record HoldResult(HoldOutcome Outcome, Hold? Hold, IReadOnlyList<string> FailedSeats)
{
    public bool Succeeded => Outcome == HoldOutcome.Held;

    public static HoldResult Won(Hold hold)
    {
        ArgumentNullException.ThrowIfNull(hold);
        return new(HoldOutcome.Held, hold, []);
    }

    public static HoldResult Taken(IReadOnlyList<string> seats)
    {
        ArgumentNullException.ThrowIfNull(seats);
        return new(HoldOutcome.SeatsTaken, null, Array.AsReadOnly(seats.ToArray()));
    }

    public static HoldResult Unknown(IReadOnlyList<string> seats)
    {
        ArgumentNullException.ThrowIfNull(seats);
        return new(HoldOutcome.UnknownSeats, null, Array.AsReadOnly(seats.ToArray()));
    }
}

public enum ConfirmOutcome
{
    Confirmed,

    // Same hold, same idempotency key, already done. The original order comes back.
    AlreadyConfirmed,

    HoldNotFound,

    // The hold lapsed before confirm. The seats may already belong to someone else.
    HoldExpired,

    // The idempotency key was already used to confirm a different hold.
    KeyReused,

    // This hold was confirmed earlier under a different idempotency key.
    ConfirmedWithOtherKey,
}

public sealed record ConfirmResult(ConfirmOutcome Outcome, Order? Order)
{
    public bool Succeeded => Outcome is ConfirmOutcome.Confirmed or ConfirmOutcome.AlreadyConfirmed;

    public static ConfirmResult New(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new(ConfirmOutcome.Confirmed, order);
    }

    public static ConfirmResult Replay(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        return new(ConfirmOutcome.AlreadyConfirmed, order);
    }

    public static ConfirmResult Failed(ConfirmOutcome outcome)
    {
        if (outcome is ConfirmOutcome.Confirmed or ConfirmOutcome.AlreadyConfirmed)
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Use New or Replay for successful confirm outcomes.");
        }
        return new(outcome, null);
    }
}

public enum ReleaseOutcome
{
    Released,
    HoldNotFound,
    AlreadySold,
}
