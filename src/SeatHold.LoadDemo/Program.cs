using System.Collections.Concurrent;
using System.Diagnostics;
using SeatHold.Core;
using SeatHold.LoadDemo;

// A flash sale in three acts: a crowd fights over the seats, some winners
// pay and some walk away, then the abandoned seats go back on sale.
var opts = DemoOptions.Parse(args);
using IBoxOffice box = opts.Api is { } api ? new HttpBoxOffice(api) : new InProcessBoxOffice(new DemoClock());
var eventId = $"drop-{DateTime.UtcNow:HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
var seatCount = opts.Rows * opts.PerRow;
var failures = new List<string>();

Console.WriteLine($"SeatHold load demo against {(opts.Api is null ? "the in-memory store, in process" : opts.Api.ToString())}");
Console.WriteLine($"Event {eventId}: {opts.Rows} rows x {opts.PerRow} seats = {seatCount} seats, {opts.Buyers} buyers, then {opts.LateBuyers} late buyers");
Console.WriteLine();

await box.CreateEventAsync(eventId, opts.Rows, opts.PerRow);

// Act 1: everybody at once.
var first = await Wave.RunAsync(box, eventId, opts.Buyers, opts.Seed);
first.Print("Wave 1");

var winners = first.Wins;
var expectedFirstWins = Math.Min(opts.Buyers, seatCount);
Check(winners.Count == expectedFirstWins, expectedFirstWins == seatCount
    ? $"{winners.Count} holds won for {seatCount} seats"
    : $"{winners.Count} holds won by {opts.Buyers} buyers for {seatCount} seats");
var heldSeats = winners.Select(w => w.Seat).ToList();
Check(heldSeats.Distinct().Count() == heldSeats.Count, $"{heldSeats.Count - heldSeats.Distinct().Count()} seats held by two buyers");
var map = await box.SeatMapAsync(eventId);
Check(map.Count(s => s.Status == SeatStatus.Held) == winners.Count, expectedFirstWins == seatCount
    ? "every seat shows as held after wave 1"
    : $"{winners.Count} seats show as held after wave 1");

// Act 2: 60% pay (and their payment callback fires twice), 10% cancel, 30% vanish.
var rng = new Random(opts.Seed);
var shuffled = winners.OrderBy(_ => rng.Next()).ToList();
var payCount = winners.Count * 6 / 10;
var cancelCount = winners.Count / 10;
var payers = shuffled.Take(payCount).ToList();
var cancellers = shuffled.Skip(payCount).Take(cancelCount).ToList();
var abandoners = shuffled.Skip(payCount + cancelCount).ToList();

var orders = new ConcurrentDictionary<string, string>();
var failedConfirms = 0;
var duplicateOrders = 0;
await Task.WhenAll(payers.Select(async w =>
{
    var key = $"pay-{w.HoldId}";
    var both = await Task.WhenAll(box.ConfirmAsync(w.HoldId, key), box.ConfirmAsync(w.HoldId, key));
    if (both[0] is null || both[1] is null)
    {
        Interlocked.Increment(ref failedConfirms);
    }
    else if (both[0] != both[1])
    {
        Interlocked.Increment(ref duplicateOrders);
    }
    orders[w.Seat] = both[0] ?? both[1] ?? "";
}));
var failedReleases = 0;
await Task.WhenAll(cancellers.Select(async w =>
{
    if (!await box.ReleaseAsync(w.HoldId))
    {
        Interlocked.Increment(ref failedReleases);
    }
}));

Console.WriteLine($"{payers.Count} buyers paid (each callback sent twice, in parallel), {cancellers.Count} cancelled, {abandoners.Count} walked away");
Check(failedConfirms == 0, $"{failedConfirms} paying buyers had a callback refused");
Check(duplicateOrders == 0, $"{duplicateOrders} retried callbacks produced a different order");
Check(failedReleases == 0, $"{failedReleases} cancelling buyers had a release refused");
map = await box.SeatMapAsync(eventId);
SeatMapPrinter.Print(map);

// Act 3: the abandoned holds lapse, nothing runs, the seats are free anyway.
if (abandoners.Count > 0)
{
    await box.WaitPastAsync(abandoners.Max(w => w.ExpiresAt));
}
map = await box.SeatMapAsync(eventId);
var freeAfterExpiry = map.Count(s => s.Status == SeatStatus.Available);
var unsoldBefore = seatCount - winners.Count;
// Over HTTP the API's own sweeper may already have run, so only the
// in-process run can say nothing has touched the seats yet.
Console.WriteLine($"Holds expired. {(opts.Api is null ? "Before any sweep the" : "The")} map shows {freeAfterExpiry} seats available " +
    $"({cancellers.Count} cancelled + {abandoners.Count} abandoned{(unsoldBefore > 0 ? $" + {unsoldBefore} never held" : "")})");
Check(freeAfterExpiry == cancellers.Count + abandoners.Count + unsoldBefore, "abandoned seats are back in the pool");
if (await box.SweepAsync() is { } swept)
{
    Console.WriteLine($"Sweeper wrote {swept} lapsed seats back to available");
}
Console.WriteLine();

var second = await Wave.RunAsync(box, eventId, opts.LateBuyers, opts.Seed + 1);
second.Print("Wave 2");
await Task.WhenAll(second.Wins.Select(async w =>
{
    orders[w.Seat] = await box.ConfirmAsync(w.HoldId, $"pay-{w.HoldId}") ?? "";
}));

map = await box.SeatMapAsync(eventId);
SeatMapPrinter.Print(map);

var sold = map.Count(s => s.Status == SeatStatus.Sold);
var orderIds = orders.Values.Where(o => o.Length > 0).ToList();
var expectedSold = payers.Count + Math.Min(opts.LateBuyers, seatCount - payers.Count);
Check(sold == expectedSold, expectedSold == seatCount
    ? $"{sold} of {seatCount} seats sold"
    : $"{sold} of {expectedSold} expected seats sold ({seatCount} total)");
Check(orderIds.Count == expectedSold && orderIds.Distinct().Count() == expectedSold,
    $"{orderIds.Distinct().Count()} distinct orders for {expectedSold} sold seats");

Console.WriteLine();
Console.WriteLine($"Result: {sold} seats sold to {orderIds.Distinct().Count()} orders, " +
    $"{first.Taken + second.Taken} 'seat taken' answers handled as normal outcomes, " +
    $"{(failures.Count == 0 ? "all invariants held" : $"{failures.Count} invariant(s) FAILED")}");
foreach (var f in failures)
{
    Console.WriteLine($"  FAILED: {f}");
}
return failures.Count == 0 ? 0 : 1;

void Check(bool ok, string what)
{
    Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {what}");
    if (!ok)
    {
        failures.Add(what);
    }
}

internal sealed record Win(string Seat, string HoldId, DateTimeOffset ExpiresAt);

internal sealed class Wave
{
    public required List<Win> Wins { get; init; }
    public int Buyers { get; init; }
    public long Attempts { get; init; }
    public long Taken { get; init; }
    public long MapReads { get; init; }
    public TimeSpan Elapsed { get; init; }

    public void Print(string name)
    {
        var calls = Attempts + MapReads;
        Console.WriteLine($"{name}: {Buyers} buyers, {Wins.Count} won a seat, {Buyers - Wins.Count} went home empty");
        Console.WriteLine($"  {Attempts} hold attempts, {Taken} lost the race (seat taken), {MapReads} seat map reads");
        Console.WriteLine($"  {Elapsed.TotalMilliseconds:F0} ms, {calls / Elapsed.TotalSeconds:F0} calls/s (hold attempts plus map reads)");
    }

    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    // Each buyer goes for a random seat. On "taken" they look at the seat map,
    // pick a random free seat and try again, until the map shows none left.
    public static async Task<Wave> RunAsync(IBoxOffice box, string eventId, int buyers, int seed)
    {
        var start = (await box.SeatMapAsync(eventId)).Where(s => s.Status == SeatStatus.Available).Select(s => s.Seat).ToList();
        long attempts = 0, taken = 0, mapReads = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Stopwatch();
        var parked = 0;
        if (buyers == 0)
        {
            allParked.TrySetResult();
        }

        var tasks = Enumerable.Range(0, buyers).Select(i => Task.Run(async () =>
        {
            var rng = new Random(seed * 100_000 + i);
            if (Interlocked.Increment(ref parked) == buyers)
            {
                allParked.TrySetResult();
            }
            if (!await gate.Task)
            {
                return null;
            }
            if (start.Count == 0)
            {
                return null;
            }
            var seat = start[rng.Next(start.Count)];
            while (true)
            {
                Interlocked.Increment(ref attempts);
                var (holdId, expires) = await box.TryHoldAsync(eventId, seat);
                if (holdId is not null)
                {
                    return new Win(seat, holdId, expires);
                }
                Interlocked.Increment(ref taken);
                Interlocked.Increment(ref mapReads);
                var free = (await box.SeatMapAsync(eventId)).Where(s => s.Status == SeatStatus.Available).ToList();
                if (free.Count == 0)
                {
                    return null;
                }
                seat = free[rng.Next(free.Count)].Seat;
            }
        })).ToArray();

        // Open the gate only once every buyer is waiting at it, so they really
        // arrive together instead of trickling in as the thread pool grows.
        Win?[] results;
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
            clock.Start();
            gate.TrySetResult(true);
            results = await Task.WhenAll(tasks);
            clock.Stop();
        }
        finally
        {
            gate.TrySetResult(false);
        }

        return new Wave
        {
            Wins = results.OfType<Win>().ToList(),
            Buyers = buyers,
            Attempts = attempts,
            Taken = taken,
            MapReads = mapReads,
            Elapsed = clock.Elapsed,
        };
    }
}
