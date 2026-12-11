using Microsoft.Extensions.Time.Testing;
using SeatHold.Core;

namespace SeatHold.Tests;

/// <summary>
/// The behaviour every ISeatStore has to show. Each store gets a subclass;
/// the in-memory one always runs, the DynamoDB one runs when DynamoDB Local
/// is reachable.
/// </summary>
public abstract partial class SeatStoreContract : IAsyncLifetime
{
    protected static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(5);

    // Start at the real time, in whole seconds. DynamoDB Local really runs TTL
    // deletes, so a clock set in the past would put the hold rows' ttl in the
    // past too and they would vanish mid-test.
    protected FakeTimeProvider Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    protected ISeatStore Store { get; private set; } = null!;

    protected abstract Task<ISeatStore> CreateStoreAsync(TimeProvider clock, SeatHoldOptions options);

    public virtual async ValueTask InitializeAsync()
    {
        Store = await CreateStoreAsync(Clock, new SeatHoldOptions { HoldDuration = HoldFor });
    }

    protected async Task UseOptionsAsync(SeatHoldOptions options) =>
        Store = await CreateStoreAsync(Clock, options);

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    protected async Task<string> SeedAsync(int rows, int seatsPerRow)
    {
        var eventId = "show-" + Guid.NewGuid().ToString("N")[..8];
        await Store.CreateSeatsAsync(eventId, SeatIds.Grid(rows, seatsPerRow));
        return eventId;
    }

    protected async Task<Hold> HoldAsync(string eventId, params string[] seats)
    {
        var result = await Store.TryHoldAsync(eventId, seats);
        Assert.True(result.Succeeded, $"expected to hold {string.Join(",", seats)} but got {result.Outcome}");
        return result.Hold!;
    }

    protected async Task<Seat> SeatAsync(string eventId, string seatId) =>
        (await Store.GetSeatMapAsync(eventId)).Single(s => s.SeatId == seatId);

    protected static string NewKey() => "pay-" + Guid.NewGuid().ToString("N");
}
