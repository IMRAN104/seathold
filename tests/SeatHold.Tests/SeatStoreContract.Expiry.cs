using SeatHold.Core;

namespace SeatHold.Tests;

public abstract partial class SeatStoreContract
{
    private static readonly TimeSpan JustPast = HoldFor + TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task Hold_is_still_live_at_the_exact_expiry_instant()
    {
        var eventId = await SeedAsync(1, 2);
        await HoldAsync(eventId, "A-1");

        Clock.Advance(HoldFor);
        var result = await Store.TryHoldAsync(eventId, ["A-1"]);

        Assert.Equal(HoldOutcome.SeatsTaken, result.Outcome);
    }

    [Fact]
    public async Task Expired_hold_is_claimable_by_the_next_buyer_without_any_sweep()
    {
        var eventId = await SeedAsync(1, 2);
        var first = await HoldAsync(eventId, "A-1");

        Clock.Advance(JustPast);
        var second = await HoldAsync(eventId, "A-1");

        Assert.NotEqual(first.HoldId, second.HoldId);
        Assert.Equal(second.HoldId, (await SeatAsync(eventId, "A-1")).HoldId);
    }

    [Fact]
    public async Task Confirm_after_expiry_is_rejected()
    {
        var eventId = await SeedAsync(1, 2);
        var hold = await HoldAsync(eventId, "A-1", "A-2");

        Clock.Advance(JustPast);
        var result = await Store.ConfirmAsync(hold.HoldId, NewKey());

        Assert.Equal(ConfirmOutcome.HoldExpired, result.Outcome);
        Assert.Null(result.Order);
        Assert.All(await Store.GetSeatMapAsync(eventId), s => Assert.Equal(SeatStatus.Available, s.Status));
    }

    [Fact]
    public async Task Late_confirm_cannot_steal_a_seat_someone_else_now_holds()
    {
        var eventId = await SeedAsync(1, 2);
        var slow = await HoldAsync(eventId, "A-1");
        Clock.Advance(JustPast);
        var fast = await HoldAsync(eventId, "A-1");

        var late = await Store.ConfirmAsync(slow.HoldId, NewKey());
        var ontime = await Store.ConfirmAsync(fast.HoldId, NewKey());

        Assert.Equal(ConfirmOutcome.HoldExpired, late.Outcome);
        Assert.Equal(ConfirmOutcome.Confirmed, ontime.Outcome);
        var seat = await SeatAsync(eventId, "A-1");
        Assert.Equal(SeatStatus.Sold, seat.Status);
        Assert.Equal(fast.HoldId, seat.HoldId);
    }

    [Fact]
    public async Task Releasing_a_lapsed_hold_leaves_the_new_holder_alone()
    {
        var eventId = await SeedAsync(1, 2);
        var old = await HoldAsync(eventId, "A-1", "A-2");
        Clock.Advance(JustPast);
        var current = await HoldAsync(eventId, "A-2");

        Assert.Equal(ReleaseOutcome.Released, await Store.ReleaseAsync(old.HoldId));

        Assert.Equal(SeatStatus.Available, (await SeatAsync(eventId, "A-1")).Status);
        var a2 = await SeatAsync(eventId, "A-2");
        Assert.Equal(SeatStatus.Held, a2.Status);
        Assert.Equal(current.HoldId, a2.HoldId);
    }

    [Fact]
    public async Task Abandoned_holds_return_to_the_pool()
    {
        var eventId = await SeedAsync(2, 5);
        foreach (var seat in SeatIds.Grid(2, 5))
        {
            await HoldAsync(eventId, seat);
        }
        Assert.All(await Store.GetSeatMapAsync(eventId), s => Assert.Equal(SeatStatus.Held, s.Status));

        // Nobody pays. Five minutes later the map already reads as free,
        // before any sweep has written a thing.
        Clock.Advance(JustPast);
        Assert.All(await Store.GetSeatMapAsync(eventId), s => Assert.Equal(SeatStatus.Available, s.Status));

        Assert.Equal(10, await Store.SweepExpiredHoldsAsync());
        Assert.Equal(0, await Store.SweepExpiredHoldsAsync());

        var rebuy = await HoldAsync(eventId, "A-1", "A-2", "A-3", "A-4", "A-5");
        Assert.Equal(5, rebuy.SeatIds.Count);
    }

    [Fact]
    public async Task Sweep_leaves_live_holds_and_sold_seats_alone()
    {
        var eventId = await SeedAsync(1, 3);
        var sold = await HoldAsync(eventId, "A-1");
        await Store.ConfirmAsync(sold.HoldId, NewKey());
        await HoldAsync(eventId, "A-2");
        Clock.Advance(TimeSpan.FromMinutes(3));
        var live = await HoldAsync(eventId, "A-3");

        Clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await Store.SweepExpiredHoldsAsync());

        var map = await Store.GetSeatMapAsync(eventId);
        Assert.Equal(SeatStatus.Sold, map[0].Status);
        Assert.Equal(SeatStatus.Available, map[1].Status);
        Assert.Equal(live.HoldId, map[2].HoldId);
    }
}
