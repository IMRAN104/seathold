using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using SeatHold.Core;
using SeatHold.InMemory;

namespace SeatHold.LoadDemo;

/// <summary>The box office as the demo sees it: either the store in-process or the HTTP API.</summary>
public interface IBoxOffice : IDisposable
{
    Task CreateEventAsync(string eventId, int rows, int seatsPerRow);
    Task<(string? HoldId, DateTimeOffset ExpiresAt)> TryHoldAsync(string eventId, string seat);
    Task<string?> ConfirmAsync(string holdId, string idempotencyKey);
    Task<bool> ReleaseAsync(string holdId);
    Task<IReadOnlyList<(string Seat, SeatStatus Status)>> SeatMapAsync(string eventId);
    Task<int?> SweepAsync();
    Task WaitPastAsync(DateTimeOffset instant);
}

/// <summary>A clock the demo can wind forward, so five minutes pass instantly.</summary>
public sealed class DemoClock : TimeProvider
{
    private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void MovePast(DateTimeOffset instant) => Interlocked.Exchange(ref _utcTicks, instant.AddSeconds(1).UtcTicks);
}

public sealed class InProcessBoxOffice(DemoClock clock) : IBoxOffice
{
    private readonly InMemorySeatStore _store = new(clock);

    public Task CreateEventAsync(string eventId, int rows, int seatsPerRow) =>
        _store.CreateSeatsAsync(eventId, SeatIds.Grid(rows, seatsPerRow));

    public async Task<(string?, DateTimeOffset)> TryHoldAsync(string eventId, string seat)
    {
        var result = await _store.TryHoldAsync(eventId, [seat]);
        return (result.Hold?.HoldId, result.Hold?.ExpiresAt ?? default);
    }

    public async Task<string?> ConfirmAsync(string holdId, string key) =>
        (await _store.ConfirmAsync(holdId, key)).Order?.OrderId;

    public async Task<bool> ReleaseAsync(string holdId) =>
        await _store.ReleaseAsync(holdId) == ReleaseOutcome.Released;

    public async Task<IReadOnlyList<(string, SeatStatus)>> SeatMapAsync(string eventId) =>
        (await _store.GetSeatMapAsync(eventId)).Select(s => (s.SeatId, s.Status)).ToList();

    public async Task<int?> SweepAsync() => await _store.SweepExpiredHoldsAsync();

    public Task WaitPastAsync(DateTimeOffset instant)
    {
        clock.MovePast(instant);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
    }
}

public sealed class HttpBoxOffice : IBoxOffice
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly HttpClient _http;

    public HttpBoxOffice(Uri baseAddress)
    {
        // A thousand buyers at once: let them all have a connection, and keep
        // any corporate proxy settings out of a localhost test.
        var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 2048 };
        _http = new HttpClient(handler) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task CreateEventAsync(string eventId, int rows, int seatsPerRow)
    {
        using var response = await _http.PutAsJsonAsync($"/events/{eventId}", new { rows, seatsPerRow }, Json);
        response.EnsureSuccessStatusCode();
    }

    public async Task<(string?, DateTimeOffset)> TryHoldAsync(string eventId, string seat)
    {
        using var response = await _http.PostAsJsonAsync($"/events/{eventId}/holds", new { seats = new[] { seat } }, Json);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return (null, default);
        }
        response.EnsureSuccessStatusCode();
        var hold = await response.Content.ReadFromJsonAsync<HoldBody>(Json)
            ?? throw new InvalidOperationException($"Empty hold response for {eventId}/{seat}");
        return (hold.HoldId, hold.ExpiresAt);
    }

    public async Task<string?> ConfirmAsync(string holdId, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/holds/{holdId}/confirm");
        request.Headers.Add("Idempotency-Key", key);
        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }
        var order = await response.Content.ReadFromJsonAsync<OrderBody>(Json)
            ?? throw new InvalidOperationException($"Empty order response for hold {holdId}");
        return order.OrderId;
    }

    public async Task<bool> ReleaseAsync(string holdId)
    {
        using var response = await _http.DeleteAsync($"/holds/{holdId}");
        return response.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<(string, SeatStatus)>> SeatMapAsync(string eventId)
    {
        var map = await _http.GetFromJsonAsync<MapBody>($"/events/{eventId}/seats", Json)
            ?? throw new InvalidOperationException($"Empty seat map response for event {eventId}");
        return map.Seats.Select(s => (s.Seat, s.Status)).ToList();
    }

    // The API runs its own sweeper on a timer; the demo does not poke it.
    public Task<int?> SweepAsync() => Task.FromResult<int?>(null);

    public async Task WaitPastAsync(DateTimeOffset instant)
    {
        var wait = instant - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait);
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed record HoldBody(string HoldId, DateTimeOffset ExpiresAt);
    private sealed record OrderBody(string OrderId);
    private sealed record SeatBody(string Seat, SeatStatus Status);
    private sealed record MapBody(List<SeatBody> Seats);
}
