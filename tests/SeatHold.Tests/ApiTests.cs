using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace SeatHold.Tests;

/// <summary>HTTP status codes and bodies over the in-memory store, with a fake clock.</summary>
public sealed class ApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));
    private readonly HttpClient _http;

    public ApiTests(WebApplicationFactory<Program> factory)
    {
        // A fresh host per test, so every test gets its own store and clock.
        _http = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(_clock)))
            .CreateClient();
    }

    [Fact]
    public async Task Hold_then_confirm_twice_returns_one_order()
    {
        await SeedAsync("gig");
        var hold = await HoldAsync("gig", "A-1", "A-2");
        var holdId = hold.GetProperty("holdId").GetString()!;

        var first = await ConfirmAsync(holdId, "pay-123");
        var retry = await ConfirmAsync(holdId, "pay-123");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await OrderIdAsync(first), await OrderIdAsync(retry));

        var map = await _http.GetFromJsonAsync<JsonElement>("/events/gig/seats");
        Assert.Equal(2, map.GetProperty("sold").GetInt32());
        Assert.Equal("sold", map.GetProperty("seats")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Taken_seat_is_a_409_naming_the_seat()
    {
        await SeedAsync("gig");
        await HoldAsync("gig", "A-3");

        var response = await _http.PostAsJsonAsync("/events/gig/holds", new { seats = new[] { "A-2", "A-3" } });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("seats_taken", body.GetProperty("error").GetString());
        Assert.Equal("A-3", body.GetProperty("seats")[0].GetString());
        var map = await _http.GetFromJsonAsync<JsonElement>("/events/gig/seats");
        Assert.Equal(1, map.GetProperty("held").GetInt32());
    }

    [Fact]
    public async Task Confirm_after_the_hold_lapses_is_410()
    {
        await SeedAsync("gig");
        var holdId = (await HoldAsync("gig", "B-1")).GetProperty("holdId").GetString()!;

        _clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        var response = await ConfirmAsync(holdId, "pay-late");

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
    }

    [Fact]
    public async Task Confirm_without_an_idempotency_key_is_400()
    {
        await SeedAsync("gig");
        var holdId = (await HoldAsync("gig", "B-2")).GetProperty("holdId").GetString()!;

        var response = await _http.PostAsync($"/holds/{holdId}/confirm", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Release_is_204_then_404()
    {
        await SeedAsync("gig");
        var holdId = (await HoldAsync("gig", "C-4")).GetProperty("holdId").GetString()!;

        Assert.Equal(HttpStatusCode.NoContent, (await _http.DeleteAsync($"/holds/{holdId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"/holds/{holdId}")).StatusCode);
    }

    [Theory]
    [InlineData("""{"seats":[]}""")]
    [InlineData("""{"seats":["A-1","A-1"]}""")]
    [InlineData("""{"seats":["front row"]}""")]
    public async Task Bad_hold_requests_are_400(string json)
    {
        await SeedAsync("gig");

        var response = await _http.PostAsync("/events/gig/holds",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task SeedAsync(string eventId) =>
        (await _http.PutAsJsonAsync($"/events/{eventId}", new { rows = 3, seatsPerRow = 5 })).EnsureSuccessStatusCode();

    private async Task<JsonElement> HoldAsync(string eventId, params string[] seats)
    {
        var response = await _http.PostAsJsonAsync($"/events/{eventId}/holds", new { seats });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<HttpResponseMessage> ConfirmAsync(string holdId, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/holds/{holdId}/confirm");
        request.Headers.Add("Idempotency-Key", key);
        return _http.SendAsync(request);
    }

    private static async Task<string> OrderIdAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetString()!;
}
