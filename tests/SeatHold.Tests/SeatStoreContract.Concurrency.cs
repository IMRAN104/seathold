using SeatHold.Core;

namespace SeatHold.Tests;

public abstract partial class SeatStoreContract
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Five_hundred_buyers_fight_over_fifty_seats_and_exactly_fifty_win(int seed)
    {
        var eventId = await SeedAsync(5, 10);
        var allSeats = SeatIds.Grid(5, 10);

        // Every buyer walks the hall in their own random order and keeps
        // trying until they land a seat or have been turned away everywhere.
        var results = await RaceAsync(500, async buyer =>
        {
            var rng = new Random(seed * 10_000 + buyer);
            foreach (var seat in allSeats.OrderBy(_ => rng.Next()))
            {
                var attempt = await Store.TryHoldAsync(eventId, [seat]);
                if (attempt.Succeeded)
                {
                    return attempt.Hold;
                }
                Assert.Equal(HoldOutcome.SeatsTaken, attempt.Outcome);
            }
            return null;
        });

        var winners = results.OfType<Hold>().ToList();
        Assert.Equal(50, winners.Count);
        Assert.Equal(450, results.Count(r => r is null));

        var wonSeats = winners.SelectMany(h => h.SeatIds).ToList();
        Assert.Equal(50, wonSeats.Distinct().Count());

        var map = await Store.GetSeatMapAsync(eventId);
        var holdBySeat = winners.ToDictionary(h => h.SeatIds.Single(), h => h.HoldId);
        Assert.All(map, s =>
        {
            Assert.Equal(SeatStatus.Held, s.Status);
            Assert.Equal(holdBySeat[s.SeatId], s.HoldId);
        });
    }

    [Fact]
    public async Task Five_hundred_buyers_on_one_seat_produce_one_hold()
    {
        var eventId = await SeedAsync(1, 1);

        var results = await RaceAsync(500, async _ => await Store.TryHoldAsync(eventId, ["A-1"]));

        var winner = Assert.Single(results, r => r.Succeeded);
        Assert.All(results.Where(r => !r.Succeeded), r => Assert.Equal(HoldOutcome.SeatsTaken, r.Outcome));
        Assert.Equal(winner.Hold!.HoldId, (await SeatAsync(eventId, "A-1")).HoldId);
    }

    [Fact]
    public async Task Overlapping_multi_seat_holds_never_share_a_seat()
    {
        var eventId = await SeedAsync(5, 10);

        // Pairs and triples starting anywhere in a row, so most requests
        // overlap with several others.
        var results = await RaceAsync(300, async buyer =>
        {
            var rng = new Random(buyer);
            var row = rng.Next(5);
            var size = 2 + rng.Next(2);
            var start = 1 + rng.Next(10 - size + 1);
            var seats = Enumerable.Range(start, size).Select(n => SeatIds.Make(row, n)).ToArray();
            return await Store.TryHoldAsync(eventId, seats);
        });

        var winners = results.Where(r => r.Succeeded).Select(r => r.Hold!).ToList();
        Assert.NotEmpty(winners);
        var wonSeats = winners.SelectMany(h => h.SeatIds).ToList();
        Assert.Equal(wonSeats.Count, wonSeats.Distinct().Count());

        var map = await Store.GetSeatMapAsync(eventId);
        var held = map.Where(s => s.Status == SeatStatus.Held).ToList();
        Assert.Equal(wonSeats.Count, held.Count);
        var owner = winners.SelectMany(h => h.SeatIds.Select(s => (Seat: s, h.HoldId))).ToDictionary(x => x.Seat, x => x.HoldId);
        Assert.All(held, s => Assert.Equal(owner[s.SeatId], s.HoldId));
    }

    [Fact]
    public async Task Parallel_confirm_retries_with_one_key_make_one_order()
    {
        var eventId = await SeedAsync(1, 3);
        var hold = await HoldAsync(eventId, "A-1", "A-2", "A-3");
        var key = NewKey();

        var results = await RaceAsync(100, async _ => await Store.ConfirmAsync(hold.HoldId, key));

        Assert.Single(results, r => r.Outcome == ConfirmOutcome.Confirmed);
        Assert.All(results, r => Assert.True(r.Succeeded, $"got {r.Outcome}"));
        Assert.Single(results.Select(r => r.Order!.OrderId).Distinct());
    }

    [Fact]
    public async Task Full_sale_under_load_sells_each_seat_exactly_once()
    {
        var eventId = await SeedAsync(5, 10);
        var allSeats = SeatIds.Grid(5, 10);

        var orders = await RaceAsync(500, async buyer =>
        {
            var rng = new Random(buyer);
            foreach (var seat in allSeats.OrderBy(_ => rng.Next()))
            {
                var attempt = await Store.TryHoldAsync(eventId, [seat]);
                if (attempt.Succeeded)
                {
                    var confirm = await Store.ConfirmAsync(attempt.Hold!.HoldId, $"buyer-{buyer}-{eventId}");
                    Assert.Equal(ConfirmOutcome.Confirmed, confirm.Outcome);
                    return confirm.Order;
                }
            }
            return null;
        });

        var sold = orders.OfType<Order>().ToList();
        Assert.Equal(50, sold.Count);
        Assert.Equal(50, sold.SelectMany(o => o.SeatIds).Distinct().Count());
        Assert.All(await Store.GetSeatMapAsync(eventId), s => Assert.Equal(SeatStatus.Sold, s.Status));
    }

    [Fact]
    public async Task Release_racing_confirm_has_exactly_one_winner()
    {
        var eventId = await SeedAsync(2, 10);

        foreach (var pair in SeatIds.Grid(2, 10).Chunk(2))
        {
            var hold = await HoldAsync(eventId, pair);
            var results = await RaceAsync(2, async who => who == 0
                ? (object)await Store.ConfirmAsync(hold.HoldId, NewKey())
                : await Store.ReleaseAsync(hold.HoldId));
            var confirm = ((ConfirmResult)results[0]).Outcome;
            var release = (ReleaseOutcome)results[1];

            var seats = (await Store.GetSeatMapAsync(eventId)).Where(s => pair.Contains(s.SeatId)).ToList();
            if (confirm == ConfirmOutcome.Confirmed)
            {
                Assert.Equal(ReleaseOutcome.AlreadySold, release);
                Assert.All(seats, s => Assert.Equal(SeatStatus.Sold, s.Status));
            }
            else
            {
                Assert.Equal(ConfirmOutcome.HoldNotFound, confirm);
                Assert.Equal(ReleaseOutcome.Released, release);
                Assert.All(seats, s => Assert.Equal(SeatStatus.Available, s.Status));
            }
        }
    }

    [Fact]
    public async Task Confirms_under_different_keys_sell_a_hold_once()
    {
        var eventId = await SeedAsync(1, 3);
        var hold = await HoldAsync(eventId, "A-1", "A-2", "A-3");

        var results = await RaceAsync(20, async _ => await Store.ConfirmAsync(hold.HoldId, NewKey()));

        Assert.Single(results, r => r.Outcome == ConfirmOutcome.Confirmed);
        Assert.All(results.Where(r => r.Outcome != ConfirmOutcome.Confirmed),
            r => Assert.Equal(ConfirmOutcome.ConfirmedWithOtherKey, r.Outcome));
    }

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Starts every buyer, waits until all of them are parked on the same
    /// gate, then opens it so they hit the store together.
    /// </summary>
    private static async Task<T[]> RaceAsync<T>(int buyers, Func<int, Task<T>> buyer)
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parked = 0;
        if (buyers == 0)
        {
            allParked.TrySetResult();
        }
        var tasks = Enumerable.Range(0, buyers).Select(i => Task.Run(async () =>
        {
            if (Interlocked.Increment(ref parked) == buyers)
            {
                allParked.TrySetResult();
            }
            if (!await gate.Task)
            {
                return default!;
            }
            return await buyer(i);
        })).ToArray();

        try
        {
            try
            {
                await allParked.Task.WaitAsync(GateTimeout);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    $"Only {Volatile.Read(ref parked)} of {buyers} buyers reached the gate within {GateTimeout.TotalSeconds:F0}s.",
                    ex);
            }
            gate.TrySetResult(true);
            return await Task.WhenAll(tasks);
        }
        finally
        {
            gate.TrySetResult(false);
        }
    }
}
