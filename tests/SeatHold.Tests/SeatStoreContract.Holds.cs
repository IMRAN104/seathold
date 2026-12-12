using SeatHold.Core;

namespace SeatHold.Tests;

public abstract partial class SeatStoreContract
{
    [Fact]
    public async Task Seeding_twice_creates_seats_once()
    {
        var eventId = await SeedAsync(2, 5);

        var again = await Store.CreateSeatsAsync(eventId, SeatIds.Grid(2, 5));

        Assert.Equal(0, again);
        var map = await Store.GetSeatMapAsync(eventId);
        Assert.Equal(10, map.Count);
        Assert.All(map, s => Assert.Equal(SeatStatus.Available, s.Status));
    }

    [Fact]
    public async Task Bad_seed_list_creates_nothing()
    {
        var eventId = "show-" + Guid.NewGuid().ToString("N")[..8];

        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.CreateSeatsAsync(eventId, null!));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateSeatsAsync(eventId, ["A-1", "bad"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateSeatsAsync(eventId, ["A-1", null!]));

        Assert.Empty(await Store.GetSeatMapAsync(eventId));
    }

    [Fact]
    public async Task Bad_event_id_is_rejected_by_every_event_operation()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateSeatsAsync("bad event", ["A-1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.CreateSeatsAsync(null!, ["A-1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync("bad event", ["A-1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync(null!, ["A-1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.GetSeatMapAsync("bad event"));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.GetSeatMapAsync(null!));
    }

    [Fact]
    public async Task Seat_map_comes_back_in_row_and_number_order()
    {
        var eventId = await SeedAsync(2, 12);

        var map = await Store.GetSeatMapAsync(eventId);

        Assert.Equal("A-1", map[0].SeatId);
        Assert.Equal("A-2", map[1].SeatId);
        Assert.Equal("A-10", map[9].SeatId);
        Assert.Equal("B-1", map[12].SeatId);
    }

    [Fact]
    public async Task Holding_a_free_seat_marks_it_held_until_expiry()
    {
        var eventId = await SeedAsync(1, 5);

        var hold = await HoldAsync(eventId, "A-2");

        var seat = await SeatAsync(eventId, "A-2");
        Assert.Equal(SeatStatus.Held, seat.Status);
        Assert.Equal(hold.HoldId, seat.HoldId);
        Assert.Equal(Clock.GetUtcNow() + HoldFor, hold.ExpiresAt);
        Assert.Equal(hold.ExpiresAt, seat.HoldExpiresAt);
    }

    [Fact]
    public async Task Second_buyer_gets_seat_taken_not_an_exception()
    {
        var eventId = await SeedAsync(1, 5);
        await HoldAsync(eventId, "A-1");

        var second = await Store.TryHoldAsync(eventId, ["A-1"]);

        Assert.Equal(HoldOutcome.SeatsTaken, second.Outcome);
        Assert.Equal(["A-1"], second.FailedSeats);
        Assert.Null(second.Hold);
    }

    [Fact]
    public async Task Multi_seat_hold_takes_every_seat()
    {
        var eventId = await SeedAsync(1, 6);

        var hold = await HoldAsync(eventId, "A-3", "A-4", "A-5");

        var map = await Store.GetSeatMapAsync(eventId);
        Assert.Equal(["A-3", "A-4", "A-5"], map.Where(s => s.HoldId == hold.HoldId).Select(s => s.SeatId));
    }

    [Fact]
    public async Task Multi_seat_hold_rolls_back_fully_when_one_seat_is_taken()
    {
        var eventId = await SeedAsync(1, 6);
        await HoldAsync(eventId, "A-4");
        var before = await Store.GetSeatMapAsync(eventId);

        var result = await Store.TryHoldAsync(eventId, ["A-2", "A-3", "A-4", "A-5"]);

        Assert.Equal(HoldOutcome.SeatsTaken, result.Outcome);
        Assert.Contains("A-4", result.FailedSeats);
        var after = await Store.GetSeatMapAsync(eventId);
        // Nothing moved, not even the version counters of the free seats.
        Assert.Equal(before, after);
        Assert.Equal(SeatStatus.Available, (await SeatAsync(eventId, "A-2")).Status);
    }

    [Fact]
    public async Task Multi_seat_hold_rolls_back_when_one_seat_is_already_sold()
    {
        var eventId = await SeedAsync(1, 6);
        var sold = await HoldAsync(eventId, "A-6");
        await Store.ConfirmAsync(sold.HoldId, NewKey());

        Clock.Advance(HoldFor * 2);
        var result = await Store.TryHoldAsync(eventId, ["A-5", "A-6"]);

        Assert.Equal(HoldOutcome.SeatsTaken, result.Outcome);
        Assert.Equal(SeatStatus.Available, (await SeatAsync(eventId, "A-5")).Status);
        Assert.Equal(SeatStatus.Sold, (await SeatAsync(eventId, "A-6")).Status);
    }

    [Fact]
    public async Task Unknown_seat_fails_the_whole_hold()
    {
        var eventId = await SeedAsync(1, 3);

        var result = await Store.TryHoldAsync(eventId, ["A-1", "Z-99"]);

        Assert.Equal(HoldOutcome.UnknownSeats, result.Outcome);
        Assert.Equal(["Z-99"], result.FailedSeats);
        Assert.Equal(SeatStatus.Available, (await SeatAsync(eventId, "A-1")).Status);
    }

    [Fact]
    public async Task Single_unknown_seat_returns_unknown_seats()
    {
        var eventId = await SeedAsync(1, 2);

        var result = await Store.TryHoldAsync(eventId, ["Z-99"]);

        Assert.Equal(HoldOutcome.UnknownSeats, result.Outcome);
        Assert.Equal(["Z-99"], result.FailedSeats);
    }

    [Fact]
    public async Task Mixed_taken_and_unknown_seats_reports_unknown_seats()
    {
        var eventId = await SeedAsync(1, 2);
        await HoldAsync(eventId, "A-1");

        var result = await Store.TryHoldAsync(eventId, ["A-1", "Z-99"]);

        Assert.Equal(HoldOutcome.UnknownSeats, result.Outcome);
        Assert.Equal(["Z-99"], result.FailedSeats);
    }

    [Fact]
    public async Task Bad_seat_lists_are_rejected_before_touching_storage()
    {
        var eventId = await SeedAsync(1, 12);

        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync(eventId, []));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync(eventId, ["A-1", "A-1"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync(eventId, ["seat one"]));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync(eventId, SeatIds.Grid(1, 11)));
    }

    [Fact]
    public async Task Release_puts_seats_back()
    {
        var eventId = await SeedAsync(1, 4);
        var hold = await HoldAsync(eventId, "A-1", "A-2");

        Assert.Equal(ReleaseOutcome.Released, await Store.ReleaseAsync(hold.HoldId));

        Assert.Equal(SeatStatus.Available, (await SeatAsync(eventId, "A-1")).Status);
        await HoldAsync(eventId, "A-1", "A-2");
        Assert.Equal(ReleaseOutcome.HoldNotFound, await Store.ReleaseAsync(hold.HoldId));
    }

    [Fact]
    public async Task Pre_cancelled_token_aborts_every_operation_without_mutating_state()
    {
        var eventId = await SeedAsync(1, 2);
        var hold = await HoldAsync(eventId, "A-1");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ct = cts.Token;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.CreateSeatsAsync(eventId, ["A-3"], ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.TryHoldAsync(eventId, ["A-2"], ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.ConfirmAsync(hold.HoldId, NewKey(), ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.ReleaseAsync(hold.HoldId, ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.GetSeatMapAsync(eventId, ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.SweepExpiredHoldsAsync(ct));

        var map = await Store.GetSeatMapAsync(eventId);
        Assert.Equal(2, map.Count);
        Assert.Equal(SeatStatus.Held, map.Single(s => s.SeatId == "A-1").Status);
        Assert.Equal(SeatStatus.Available, map.Single(s => s.SeatId == "A-2").Status);
    }

    [Fact]
    public async Task Mutating_options_after_store_creation_does_not_change_store_behaviour()
    {
        var options = new SeatHoldOptions { HoldDuration = TimeSpan.FromMinutes(2), MaxSeatsPerHold = 2 };
        await UseOptionsAsync(options);
        options.HoldDuration = TimeSpan.FromMinutes(99);
        options.MaxSeatsPerHold = 50;

        var eventId = await SeedAsync(1, 5);
        var hold = await HoldAsync(eventId, "A-1", "A-2");

        Assert.Equal(Clock.GetUtcNow() + TimeSpan.FromMinutes(2), hold.ExpiresAt);
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryHoldAsync(eventId, ["A-3", "A-4", "A-5"]));
    }
}
