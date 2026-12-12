using SeatHold.Core;

namespace SeatHold.Tests;

public abstract partial class SeatStoreContract
{
    [Fact]
    public async Task The_largest_allowed_hold_can_be_confirmed()
    {
        await UseOptionsAsync(new SeatHoldOptions { HoldDuration = HoldFor, MaxSeatsPerHold = SeatHoldOptions.MaxSeatsLimit });
        var eventId = await SeedAsync(1, SeatHoldOptions.MaxSeatsLimit);
        var hold = await HoldAsync(eventId, [.. SeatIds.Grid(1, SeatHoldOptions.MaxSeatsLimit)]);

        var result = await Store.ConfirmAsync(hold.HoldId, NewKey());

        Assert.Equal(ConfirmOutcome.Confirmed, result.Outcome);
        Assert.All(await Store.GetSeatMapAsync(eventId), s => Assert.Equal(SeatStatus.Sold, s.Status));
    }

    [Fact]
    public async Task Confirm_sells_the_seats_and_writes_the_order()
    {
        var eventId = await SeedAsync(1, 4);
        var hold = await HoldAsync(eventId, "A-1", "A-2");
        var key = NewKey();

        var result = await Store.ConfirmAsync(hold.HoldId, key);

        Assert.Equal(ConfirmOutcome.Confirmed, result.Outcome);
        var order = result.Order!;
        Assert.Equal(hold.HoldId, order.HoldId);
        Assert.Equal(key, order.IdempotencyKey);
        Assert.Equal(["A-1", "A-2"], order.SeatIds);
        var map = await Store.GetSeatMapAsync(eventId);
        Assert.Equal(SeatStatus.Sold, map[0].Status);
        Assert.Equal(SeatStatus.Sold, map[1].Status);
        Assert.Null(map[0].HoldExpiresAt);
    }

    [Fact]
    public async Task Confirm_retried_with_the_same_key_returns_the_same_order()
    {
        var eventId = await SeedAsync(1, 4);
        var hold = await HoldAsync(eventId, "A-1", "A-2");
        var key = NewKey();

        var first = await Store.ConfirmAsync(hold.HoldId, key);
        var mapAfterFirst = await Store.GetSeatMapAsync(eventId);
        // The payment provider retries well after the hold would have lapsed.
        Clock.Advance(TimeSpan.FromHours(1));
        var retry = await Store.ConfirmAsync(hold.HoldId, key);

        Assert.Equal(ConfirmOutcome.Confirmed, first.Outcome);
        Assert.Equal(ConfirmOutcome.AlreadyConfirmed, retry.Outcome);
        Assert.Equal(first.Order!.OrderId, retry.Order!.OrderId);
        Assert.Equal(first.Order.ConfirmedAt, retry.Order.ConfirmedAt);
        Assert.Equal(first.Order.SeatIds, retry.Order.SeatIds);
        Assert.Equal(mapAfterFirst, await Store.GetSeatMapAsync(eventId));
    }

    [Fact]
    public async Task Same_key_on_a_different_hold_is_refused()
    {
        var eventId = await SeedAsync(1, 4);
        var one = await HoldAsync(eventId, "A-1");
        var two = await HoldAsync(eventId, "A-2");
        var key = NewKey();
        await Store.ConfirmAsync(one.HoldId, key);

        var result = await Store.ConfirmAsync(two.HoldId, key);

        Assert.Equal(ConfirmOutcome.KeyReused, result.Outcome);
        Assert.Equal(SeatStatus.Held, (await SeatAsync(eventId, "A-2")).Status);
    }

    [Fact]
    public async Task Confirmed_hold_cannot_be_confirmed_again_under_another_key()
    {
        var eventId = await SeedAsync(1, 2);
        var hold = await HoldAsync(eventId, "A-1");
        await Store.ConfirmAsync(hold.HoldId, NewKey());

        var result = await Store.ConfirmAsync(hold.HoldId, NewKey());

        Assert.Equal(ConfirmOutcome.ConfirmedWithOtherKey, result.Outcome);
    }

    [Fact]
    public async Task Confirm_of_an_unknown_or_released_hold_is_not_found()
    {
        var eventId = await SeedAsync(1, 2);
        var hold = await HoldAsync(eventId, "A-1");
        await Store.ReleaseAsync(hold.HoldId);

        Assert.Equal(ConfirmOutcome.HoldNotFound, (await Store.ConfirmAsync(hold.HoldId, NewKey())).Outcome);
        Assert.Equal(ConfirmOutcome.HoldNotFound, (await Store.ConfirmAsync(Hold.NewId(), NewKey())).Outcome);
    }

    [Fact]
    public async Task Null_hold_id_is_rejected_by_confirm_and_release()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.ConfirmAsync(null!, NewKey()));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.ReleaseAsync(null!));
    }

    [Fact]
    public async Task Sold_seats_cannot_be_released()
    {
        var eventId = await SeedAsync(1, 2);
        var hold = await HoldAsync(eventId, "A-1");
        await Store.ConfirmAsync(hold.HoldId, NewKey());

        Assert.Equal(ReleaseOutcome.AlreadySold, await Store.ReleaseAsync(hold.HoldId));
        Assert.Equal(SeatStatus.Sold, (await SeatAsync(eventId, "A-1")).Status);
    }

    [Fact]
    public async Task Sold_seat_never_becomes_claimable_again()
    {
        var eventId = await SeedAsync(1, 2);
        var hold = await HoldAsync(eventId, "A-1");
        await Store.ConfirmAsync(hold.HoldId, NewKey());

        Clock.Advance(TimeSpan.FromDays(3));
        await Store.SweepExpiredHoldsAsync();

        Assert.Equal(HoldOutcome.SeatsTaken, (await Store.TryHoldAsync(eventId, ["A-1"])).Outcome);
    }
}
