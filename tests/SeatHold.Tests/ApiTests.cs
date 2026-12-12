using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using SeatHold.Core;

namespace SeatHold.Tests;

/// <summary>HTTP status codes and bodies over the in-memory store, with a fake clock.</summary>
public sealed class ApiTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero));
    private readonly WebApplicationFactory<Program> _factory;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public ApiTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        // A fresh host per test, so every test gets its own store and clock.
        _host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(_clock)));
        _http = _host.CreateClient();
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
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
        Assert.Equal("hold_expired", await ErrorAsync(response));
    }

    [Fact]
    public async Task Confirm_without_an_idempotency_key_is_400()
    {
        await SeedAsync("gig");
        var holdId = (await HoldAsync("gig", "B-2")).GetProperty("holdId").GetString()!;

        var response = await _http.PostAsync($"/holds/{holdId}/confirm", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("missing_idempotency_key", await ErrorAsync(response));
    }

    [Fact]
    public async Task Release_is_204_then_404()
    {
        await SeedAsync("gig");
        var holdId = (await HoldAsync("gig", "C-4")).GetProperty("holdId").GetString()!;

        var first = await _http.DeleteAsync($"/holds/{holdId}");
        var second = await _http.DeleteAsync($"/holds/{holdId}");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        Assert.Equal("hold_not_found", await ErrorAsync(second));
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
        Assert.Equal("bad_seats", await ErrorAsync(response));
    }

    [Fact]
    public async Task Hold_on_missing_seats_is_404_naming_them()
    {
        await SeedAsync("gig");

        var response = await _http.PostAsJsonAsync("/events/gig/holds", new { seats = new[] { "A-1", "Z-9" } });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("unknown_seats", body.GetProperty("error").GetString());
        Assert.Equal("Z-9", body.GetProperty("seats")[0].GetString());
    }

    [Fact]
    public async Task Seat_map_of_an_unknown_event_is_404_and_a_bad_id_is_400()
    {
        var missing = await _http.GetAsync("/events/nobody/seats");
        var bad = await _http.GetAsync("/events/no%20spaces/seats");

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("event_not_found", await ErrorAsync(missing));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("bad_event_id", await ErrorAsync(bad));
    }

    [Fact]
    public async Task Bad_event_id_on_put_and_post_is_400()
    {
        var put = await _http.PutAsJsonAsync("/events/no%20spaces", new { rows = 1, seatsPerRow = 1 });
        var post = await _http.PostAsJsonAsync("/events/no%20spaces/holds", new { seats = new[] { "A-1" } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal("bad_event_id", await ErrorAsync(put));
        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        Assert.Equal("bad_event_id", await ErrorAsync(post));
    }

    [Fact]
    public async Task Confirm_of_unknown_hold_is_404_with_hold_not_found()
    {
        var response = await ConfirmAsync("missing-hold", "pay-1");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("hold_not_found", await ErrorAsync(response));
    }

    [Fact]
    public async Task Seeding_reports_created_and_total_counts()
    {
        var first = await _http.PutAsJsonAsync("/events/gig", new { rows = 2, seatsPerRow = 3 });
        var second = await _http.PutAsJsonAsync("/events/gig", new { rows = 2, seatsPerRow = 3 });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(6, firstBody.GetProperty("created").GetInt32());
        Assert.Equal(6, firstBody.GetProperty("total").GetInt32());
        Assert.Equal(0, secondBody.GetProperty("created").GetInt32());
        Assert.Equal(6, secondBody.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Key_reuse_and_second_keys_are_409()
    {
        await SeedAsync("gig");
        var one = (await HoldAsync("gig", "A-1")).GetProperty("holdId").GetString()!;
        var two = (await HoldAsync("gig", "A-2")).GetProperty("holdId").GetString()!;
        await ConfirmAsync(one, "pay-1");

        var reused = await ConfirmAsync(two, "pay-1");
        var otherKey = await ConfirmAsync(one, "pay-2");

        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal("key_reused", await ErrorAsync(reused));
        Assert.Equal(HttpStatusCode.Conflict, otherKey.StatusCode);
        Assert.Equal("already_confirmed", await ErrorAsync(otherKey));
    }

    [Fact]
    public async Task Releasing_a_sold_hold_is_409()
    {
        await SeedAsync("gig");
        var holdId = (await HoldAsync("gig", "A-1")).GetProperty("holdId").GetString()!;
        await ConfirmAsync(holdId, "pay-1");

        var response = await _http.DeleteAsync($"/holds/{holdId}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("already_sold", await ErrorAsync(response));
    }

    [Fact]
    public async Task More_than_ten_seats_is_400()
    {
        await SeedAsync("gig");

        var response = await _http.PostAsJsonAsync("/events/gig/holds", new { seats = Core.SeatIds.Grid(1, 11) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_seats", await ErrorAsync(response));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(53, 5)]
    [InlineData(3, 0)]
    [InlineData(3, 201)]
    public async Task Seeding_outside_the_layout_bounds_is_400(int rows, int seatsPerRow)
    {
        var response = await _http.PutAsJsonAsync("/events/gig", new { rows, seatsPerRow });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_layout", await ErrorAsync(response));
    }

    [Fact]
    public async Task Malformed_json_body_is_400_with_api_error_shape()
    {
        var response = await _http.PostAsync("/events/gig/holds",
            new StringContent("{bad", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", await ErrorAsync(response));
    }

    [Fact]
    public async Task Unexpected_store_failure_is_500_with_api_error_shape()
    {
        using var failingHost = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ISeatStore>(new FailingSeatStore())));
        using var client = failingHost.CreateClient();

        var response = await client.GetAsync("/events/gig/seats");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("internal_error", body.GetProperty("error").GetString());
        Assert.DoesNotContain("simulated store failure", body.GetProperty("message").GetString() ?? "");
    }

    [Fact]
    public async Task Root_endpoint_answers_ok()
    {
        var response = await _http.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("SeatHold is up", text);
    }

    [Fact]
    public async Task Busy_store_is_503_with_retry_after()
    {
        using var host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ISeatStore>(new StubSeatStore
            {
                OnConfirm = (_, _) => throw new SeatStoreBusyException("contended"),
            })));
        using var client = host.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/holds/h1/confirm");
        request.Headers.Add("Idempotency-Key", "pay-1");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("Retry-After").Single());
        Assert.Equal("busy", await ErrorAsync(response));
    }

    [Fact]
    public async Task Unexpected_hold_outcome_is_500()
    {
        using var host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ISeatStore>(new StubSeatStore
            {
                OnTryHold = (_, _) => Task.FromResult(new HoldResult((HoldOutcome)99, null, [])),
            })));
        using var client = host.CreateClient();

        var response = await client.PostAsJsonAsync("/events/gig/holds", new { seats = new[] { "A-1" } });

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("internal_error", await ErrorAsync(response));
    }

    [Fact]
    public async Task Unexpected_confirm_outcome_is_500()
    {
        using var host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ISeatStore>(new StubSeatStore
            {
                OnConfirm = (_, _) => Task.FromResult(new ConfirmResult((ConfirmOutcome)99, null)),
            })));
        using var client = host.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Post, "/holds/h1/confirm");
        request.Headers.Add("Idempotency-Key", "pay-1");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("internal_error", await ErrorAsync(response));
    }

    [Fact]
    public async Task Unexpected_release_outcome_is_500()
    {
        using var host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton<ISeatStore>(new StubSeatStore
            {
                OnRelease = _ => Task.FromResult((ReleaseOutcome)99),
            })));
        using var client = host.CreateClient();

        var response = await client.DeleteAsync("/holds/h1");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("internal_error", await ErrorAsync(response));
    }

    [Theory]
    [InlineData("POST", "/events/gig/holds", "null")]
    [InlineData("POST", "/events/gig/holds", "")]
    [InlineData("PUT", "/events/gig", "null")]
    [InlineData("PUT", "/events/gig", "")]
    public async Task Null_or_empty_json_body_is_400_with_api_error_shape(string method, string path, string body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", await ErrorAsync(response));
    }

    private sealed class StubSeatStore : ISeatStore
    {
        public Func<string, IReadOnlyList<string>, Task<HoldResult>>? OnTryHold { get; init; }

        public Func<string, string, Task<ConfirmResult>>? OnConfirm { get; init; }

        public Func<string, Task<ReleaseOutcome>>? OnRelease { get; init; }

        public Task<int> CreateSeatsAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<HoldResult> TryHoldAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default) =>
            (OnTryHold ?? throw new NotSupportedException())(eventId, seatIds);

        public Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default) =>
            (OnConfirm ?? throw new NotSupportedException())(holdId, idempotencyKey);

        public Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default) =>
            (OnRelease ?? throw new NotSupportedException())(holdId);

        public Task<IReadOnlyList<Seat>> GetSeatMapAsync(string eventId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<int> SweepExpiredHoldsAsync(CancellationToken ct = default) =>
            Task.FromResult(0);
    }

    private sealed class FailingSeatStore : ISeatStore
    {
        public Task<int> CreateSeatsAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default) =>
            throw new InvalidOperationException("simulated store failure");

        public Task<HoldResult> TryHoldAsync(string eventId, IReadOnlyList<string> seatIds, CancellationToken ct = default) =>
            throw new InvalidOperationException("simulated store failure");

        public Task<ConfirmResult> ConfirmAsync(string holdId, string idempotencyKey, CancellationToken ct = default) =>
            throw new InvalidOperationException("simulated store failure");

        public Task<ReleaseOutcome> ReleaseAsync(string holdId, CancellationToken ct = default) =>
            throw new InvalidOperationException("simulated store failure");

        public Task<IReadOnlyList<Seat>> GetSeatMapAsync(string eventId, CancellationToken ct = default) =>
            throw new InvalidOperationException("simulated store failure");

        public Task<int> SweepExpiredHoldsAsync(CancellationToken ct = default) =>
            Task.FromResult(0);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    private async Task SeedAsync(string eventId) =>
        (await _http.PutAsJsonAsync($"/events/{eventId}", new { rows = 3, seatsPerRow = 5 })).EnsureSuccessStatusCode();

    private async Task<JsonElement> HoldAsync(string eventId, params string[] seats)
    {
        var response = await _http.PostAsJsonAsync($"/events/{eventId}/holds", new { seats });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var holdId = body.GetProperty("holdId").GetString()!;
        Assert.Equal($"/holds/{holdId}", response.Headers.Location?.ToString());
        return body;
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
