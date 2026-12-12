using SeatHold.Core;

namespace SeatHold.Tests;

public sealed class CoreTests
{
    [Fact]
    public void Hold_create_defensively_copies_and_protects_seat_ids()
    {
        var input = new List<string> { "A-1", "A-2" };
        var hold = Hold.Create("gig", input, DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5));

        input[0] = "Z-9";

        Assert.Equal(["A-1", "A-2"], hold.SeatIds);
        var list = Assert.IsAssignableFrom<IList<string>>(hold.SeatIds);
        Assert.Throws<NotSupportedException>(() => list[0] = "Z-9");
    }

    [Fact]
    public void Hold_result_factories_defensively_copy_and_protect_failed_seats()
    {
        var takenInput = new List<string> { "A-1" };
        var unknownInput = new List<string> { "Z-9" };

        var taken = HoldResult.Taken(takenInput);
        var unknown = HoldResult.Unknown(unknownInput);
        takenInput[0] = "B-1";
        unknownInput[0] = "B-2";

        Assert.Equal(["A-1"], taken.FailedSeats);
        Assert.Equal(["Z-9"], unknown.FailedSeats);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)taken.FailedSeats)[0] = "C-1");
        Assert.Throws<NotSupportedException>(() => ((IList<string>)unknown.FailedSeats)[0] = "C-2");
    }

    [Theory]
    [InlineData(ConfirmOutcome.Confirmed)]
    [InlineData(ConfirmOutcome.AlreadyConfirmed)]
    public void Confirm_result_failed_rejects_success_outcomes(ConfirmOutcome outcome) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ConfirmResult.Failed(outcome));

    [Fact]
    public void Result_factories_reject_null_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => HoldResult.Won(null!));
        Assert.Throws<ArgumentNullException>(() => HoldResult.Taken(null!));
        Assert.Throws<ArgumentNullException>(() => HoldResult.Unknown(null!));
        Assert.Throws<ArgumentNullException>(() => ConfirmResult.New(null!));
        Assert.Throws<ArgumentNullException>(() => ConfirmResult.Replay(null!));
    }
}
