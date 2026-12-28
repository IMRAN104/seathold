using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SeatHold.Api;
using SeatHold.Core;

namespace SeatHold.Tests;

/// <summary>Content negotiation, the HTML shells and the static web UI assets.</summary>
public sealed partial class UiTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private const string Browser = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _http;

    public UiTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        // A fresh host per test so the in-memory store starts empty.
        _host = factory.WithWebHostBuilder(_ => { });
        _http = _host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        _http.Dispose();
        _host.Dispose();
    }

    [Theory]
    [InlineData("text/html", true)]
    [InlineData(Browser, true)]
    [InlineData("text/html, text/plain;q=0.5", true)]
    [InlineData("TEXT/HTML", true)]
    [InlineData("application/json", false)]
    [InlineData("*/*", false)]
    [InlineData(null, false)]
    [InlineData("text/*", false)]
    [InlineData("text/html;q=0", false)]
    [InlineData("text/plain, text/html;q=0.5", false)]
    [InlineData("text/plain, text/html", false)]
    [InlineData("not a media type", false)]
    [InlineData("text/html;level=1, text/html;q=0, text/plain;q=0.8", false)]
    [InlineData("text/html;level=1", false)]
    [InlineData("text/html;charset=utf-8", true)]
    [InlineData("text/html;level=1, */*;q=0.9, text/plain;q=0.5", false)]
    public async Task Root_negotiates_html_or_plain_text(string? accept, bool html)
    {
        var response = await GetAsync("/", accept);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Accept", response.Headers.Vary);
        var body = await response.Content.ReadAsStringAsync();
        if (html)
        {
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("<!doctype html>", body);
        }
        else
        {
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("SeatHold is up", body);
        }
    }

    [Theory]
    [InlineData("text/html", true)]
    [InlineData(Browser, true)]
    [InlineData("text/html, application/json;q=0.9", true)]
    [InlineData("application/json", false)]
    [InlineData("application/json, text/html;q=0.9", false)]
    [InlineData("application/json, text/html", false)]
    [InlineData("application/*, text/html;q=0.8", false)]
    [InlineData("*/*", false)]
    [InlineData(null, false)]
    [InlineData("text/html;q=0, */*", false)]
    [InlineData("text/html;level=1, text/html;q=0, application/json;q=0.8", false)]
    [InlineData("text/html;level=1, application/json;q=0.8", false)]
    [InlineData("text/html;charset=UTF-8, application/json;q=0.8", true)]
    [InlineData("text/html;level=1;q=0.1, text/html, application/json;q=0.9", true)]
    [InlineData("text/html;charset=iso-8859-1, application/json;q=0.5", false)]
    [InlineData("text/html;level=1, */*;q=0.9, application/json;q=0.5", false)]
    [InlineData("text/html;level=1, text/html;charset=utf-8;q=0.9, application/json;q=0.5", true)]
    public async Task Seat_map_negotiates_html_or_json(string? accept, bool html)
    {
        await SeedAsync("gig");

        var response = await GetAsync("/events/gig/seats", accept);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Accept", response.Headers.Vary);
        if (html)
        {
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
            Assert.Contains("id=\"seat-grid\"", await response.Content.ReadAsStringAsync());
        }
        else
        {
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            var map = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("gig", map.GetProperty("eventId").GetString());
            Assert.Equal(6, map.GetProperty("available").GetInt32());
            Assert.Equal("A-1", map.GetProperty("seats")[0].GetProperty("seat").GetString());
        }
    }

    [Fact]
    public async Task Unknown_event_is_still_404_json_but_html_gets_the_shell()
    {
        var json = await GetAsync("/events/nope/seats", "application/json");
        Assert.Equal(HttpStatusCode.NotFound, json.StatusCode);
        Assert.Contains("Accept", json.Headers.Vary);
        Assert.Equal("event_not_found", (await json.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        var html = await GetAsync("/events/nope/seats", "text/html");
        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        Assert.Contains("id=\"empty-state\"", await html.Content.ReadAsStringAsync());

        var bad = await GetAsync("/events/bad.id/seats", "text/html");
        Assert.Equal(HttpStatusCode.OK, bad.StatusCode);
        var badJson = await GetAsync("/events/bad.id/seats", null);
        Assert.Equal(HttpStatusCode.BadRequest, badJson.StatusCode);
    }

    [Fact]
    public async Task Event_url_redirects_browsers_to_the_seat_map_and_put_still_seeds()
    {
        await SeedAsync("gig");

        var browser = await GetAsync("/events/gig", Browser);
        Assert.Equal(HttpStatusCode.Redirect, browser.StatusCode);
        Assert.Equal("/events/gig/seats", browser.Headers.Location?.ToString());
        Assert.Contains("Accept", browser.Headers.Vary);

        var api = await GetAsync("/events/gig", "application/json");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, api.StatusCode);
    }

    [Theory]
    [InlineData("/index.html", "/")]
    [InlineData("/seats.html", "/events/demo/seats")]
    public async Task Raw_shell_files_are_not_served(string path, string target)
    {
        var response = await GetAsync(path, Browser);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(target, response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Landing_has_brand_shell_theme_init_language_and_cta()
    {
        var html = await PageAsync("/");

        Assert.Contains("<span class=\"brand-name\" lang=\"en\">Imran Emon</span>", html);
        Assert.Contains("<a class=\"product-name\" href=\"/\" lang=\"en\">SeatHold</a>", html);
        Assert.Contains("href=\"https://github.com/IMRAN104\"", html);
        Assert.Contains("href=\"https://github.com/IMRAN104/seathold\"", html);
        Assert.Contains("href=\"/#about\"", html);
        Assert.Contains("id=\"about\"", html);
        Assert.Contains("M4 5H9V7H7.5V17H9V19H4V17H5.5V7H4Z", html);
        Assert.Contains("<option value=\"en\" lang=\"en\">EN</option>", html);
        Assert.Contains("<option value=\"bn\" lang=\"bn\">বাংলা</option>", html);
        Assert.Contains("class=\"btn btn-primary btn-large\" href=\"/events/demo/seats\"", html);
        Assert.Contains("id=\"theme-toggle\"", html);
        Assert.Contains("data-year", html);

        // The theme script runs before any stylesheet so the first paint has the right theme.
        var themeInit = html.IndexOf("localStorage.getItem(\"ie.theme\")", StringComparison.Ordinal);
        var stylesheet = html.IndexOf("<link rel=\"stylesheet\"", StringComparison.Ordinal);
        Assert.InRange(themeInit, 0, stylesheet);
        Assert.DoesNotContain("{{", html);
    }

    [Fact]
    public async Task Seats_shell_has_legend_summary_empty_state_and_live_regions()
    {
        await SeedAsync("gig");
        var html = await PageAsync("/events/gig/seats");

        foreach (var id in new[]
        {
            "seat-grid", "empty-state", "seed-hint", "panel-select", "panel-hold", "panel-expired", "panel-receipt",
            "hold-button", "confirm-button", "release-button", "countdown", "refresh-button", "seat-list", "map-notice",
        })
        {
            Assert.Contains($"id=\"{id}\"", html);
        }
        Assert.Contains("class=\"legend\"", html);
        Assert.Contains("data-i18n=\"state.heldOthers\"", html);
        Assert.Contains("data-i18n=\"state.heldYou\"", html);
        Assert.Contains("id=\"banner\" role=\"status\" aria-live=\"polite\"", html);
        Assert.Contains("role=\"timer\"", html);
        Assert.Contains("aria-current=\"page\"", html);
        Assert.Contains("data-max-seats=\"10\" data-hold-seconds=\"300\"", html);
        Assert.DoesNotContain("{{", html);
    }

    [Fact]
    public async Task Shells_carry_the_effective_hold_settings()
    {
        using var host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.AddSingleton(new SeatHoldOptions { MaxSeatsPerHold = 4, HoldDuration = TimeSpan.FromSeconds(90) })));
        using var http = host.CreateClient();

        foreach (var path in new[] { "/", "/events/demo/seats" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Accept", "text/html");
            var html = await (await http.SendAsync(request)).Content.ReadAsStringAsync();
            Assert.Contains("data-max-seats=\"4\" data-hold-seconds=\"90\"", html);
        }
    }

    [Theory]
    [InlineData("text/html;level=1;q=0.2, text/html;q=0.7", 0.7)]
    [InlineData("text/html;charset=utf-8;q=0.3, text/html;q=0.7", 0.3)]
    [InlineData("text/html;charset=\"utf-8\";q=0.4, text/*", 0.4)]
    [InlineData("text/html;level=2, text/*;q=0.6", 0.6)]
    [InlineData("text/html;level=1", 0.0)]
    public void Quality_honors_media_type_parameters(string accept, double expected)
    {
        Assert.True(Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParseList([accept], out var ranges));

        Assert.Equal(expected, WebUi.Quality(ranges, "text/html"), 3);
    }

    [Theory]
    [InlineData("/Events/gig/Seats")]
    [InlineData("/%65vents/gig/seats")]
    [InlineData("/events/gig/%73eats/")]
    public async Task Seat_map_route_is_decoded_and_case_insensitive_so_the_script_must_be_too(string path)
    {
        await SeedAsync("gig");

        var html = await GetAsync(path, "text/html");
        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        Assert.Contains("id=\"seat-grid\"", await html.Content.ReadAsStringAsync());

        // The page reads the event id from its own URL, decoding every segment and comparing
        // case-insensitively; anything it can't read is invalid, never the demo.
        var seats = await _http.GetStringAsync("/js/seats.js");
        Assert.Contains("parts.map(part => decodeURIComponent(part))", seats);
        Assert.Contains("events.toLowerCase() === \"events\" && seats.toLowerCase() === \"seats\"", seats);
        Assert.Contains("const badEventPath = pathEvent === null;", seats);
        Assert.DoesNotContain("let eventId = \"demo\"", seats);
    }

    [Fact]
    public async Task Seats_script_guards_the_reservation_lifecycle()
    {
        var seats = await _http.GetStringAsync("/js/seats.js");

        // Malformed percent escapes show the invalid-event state instead of throwing.
        Assert.Matches(@"try \{\s*decoded = parts\.map\(part => decodeURIComponent\(part\)\);\s*\} catch \{", seats);
        Assert.Contains("state.fatal = \"invalid\"", seats);
        // A lost hold response blocks Hold until a fresh seat map settles it.
        Assert.Contains("state.holdCheck = { seats }", seats);
        Assert.Contains("settleHoldCheck()", seats);
        // Release is off while a confirmation is unresolved, and a sold hold replays the key.
        Assert.Contains("Boolean(state.hold.confirmPending)", seats);
        Assert.Contains("res.error === \"already_sold\" && hold.key", seats);
        // A busy confirmation wrote nothing, so it doesn't leave the confirmation pending.
        Assert.Contains("hold.confirmPending = earlierUncertain", seats);
        // Only the API's busy code counts as busy; a bare gateway 503 stays uncertain.
        Assert.Contains("const isBusy = res => res.status === 503 && res.error === \"busy\";", seats);
        Assert.DoesNotContain("res.status === 503)", seats);
        // A 201 whose body can't be read is treated like a lost response.
        Assert.Contains("res.status === 201 && validHold(res.data)", seats);
        Assert.Contains("res.status >= 500 || (res.status >= 200 && res.status < 300)", seats);
        // "Held by you" also needs the hold's own expiry.
        Assert.Contains("function heldByMe(id)", seats);
        Assert.Contains("holdExpiresAt", seats);
        // Retry-After is read, and chips are only rebuilt when their seats change.
        Assert.Contains("\"Retry-After\"", seats);
        Assert.Contains("container.dataset.ids === key", seats);
        Assert.Contains("\"action-banner\"", seats);
    }

    [Fact]
    public async Task Seats_shell_puts_write_errors_next_to_the_booking_buttons()
    {
        var html = await PageAsync("/events/demo/seats");

        var summary = html.IndexOf("id=\"summary\"", StringComparison.Ordinal);
        var actionBanner = html.IndexOf("id=\"action-banner\" role=\"status\" aria-live=\"polite\"", StringComparison.Ordinal);
        var holdButton = html.IndexOf("id=\"hold-button\"", StringComparison.Ordinal);
        Assert.True(summary > 0 && actionBanner > summary && holdButton > actionBanner,
            "the action banner belongs inside the summary, before the booking buttons");

        var js = await _http.GetStringAsync("/js/i18n.js");
        foreach (var key in new[] { "error.busyRetry", "error.busyRetryOne", "error.holdNotPlaced", "error.holdMaybePlaced" })
        {
            Assert.Contains($"\"{key}\":", js);
        }
    }

    [Fact]
    public async Task Long_event_ids_wrap_instead_of_overflowing()
    {
        var css = await _http.GetStringAsync("/css/app.css");

        Assert.Matches(@"\.page-head-text \{[^}]*min-width: 0;", css);
        Assert.Matches(@"\.page-head-text \.eyebrow \{[^}]*overflow-wrap: anywhere;", css);
    }

    [Fact]
    public void Fill_replaces_every_placeholder()
    {
        var options = new SeatHoldOptions { MaxSeatsPerHold = 12, HoldDuration = TimeSpan.FromMilliseconds(1500) };

        var filled = WebUi.Fill("{{MAX_SEATS}}/{{HOLD_SECONDS}}/{{MAX_SEATS}}", options);

        Assert.Equal("12/2/12", filled);
    }

    [Theory]
    [InlineData("/css/brand.css", "text/css", "public, max-age=3600")]
    [InlineData("/css/app.css", "text/css", "public, max-age=3600")]
    [InlineData("/js/i18n.js", "text/javascript", "public, max-age=3600")]
    [InlineData("/js/theme.js", "text/javascript", "public, max-age=3600")]
    [InlineData("/js/site.js", "text/javascript", "public, max-age=3600")]
    [InlineData("/js/seats.js", "text/javascript", "public, max-age=3600")]
    [InlineData("/favicon.svg", "image/svg+xml", "public, max-age=3600")]
    [InlineData("/fonts/noto-sans-bengali-regular.woff2", "font/woff2", "public, max-age=31536000, immutable")]
    [InlineData("/fonts/noto-sans-bengali-bold.woff2", "font/woff2", "public, max-age=31536000, immutable")]
    public async Task Static_assets_are_served_with_cache_headers(string path, string contentType, string cacheControl)
    {
        var response = await _http.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(cacheControl, response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Brand_css_has_both_themes_and_the_bengali_font()
    {
        var css = await _http.GetStringAsync("/css/brand.css");

        Assert.Contains("--accent: #0f5c5a;", css);
        Assert.Contains("--accent: #5eead4;", css);
        Assert.Contains("--logo-fg: #0b1220;", css);
        Assert.Contains("[data-theme=\"dark\"]", css);
        Assert.Contains("url(\"/fonts/noto-sans-bengali-regular.woff2\")", css);
        Assert.Contains("url(\"/fonts/noto-sans-bengali-bold.woff2\")", css);
        Assert.Contains("font-display: swap;", css);
        Assert.Contains("prefers-reduced-motion", css);
        Assert.Contains("forced-colors", css);
    }

    [Fact]
    public async Task Dictionaries_have_matching_keys_and_cover_every_page_key()
    {
        var js = await _http.GetStringAsync("/js/i18n.js");
        var en = Keys(js, "en");
        var bn = Keys(js, "bn");

        Assert.True(en.Count > 100, $"only {en.Count} English keys found");
        Assert.Equal(en.Order(StringComparer.Ordinal), bn.Order(StringComparer.Ordinal));
        Assert.Contains("ie.locale", js);
        Assert.Contains("bn-BD", js);
        Assert.Contains("আসন বেছে নিন", js);

        foreach (var path in new[] { "/", "/events/demo/seats" })
        {
            var html = await PageAsync(path);
            foreach (Match m in PageKey().Matches(html))
            {
                var key = m.Groups["key"].Value;
                Assert.True(key == "hold.duration" || en.Contains(key), $"{path} uses missing key {key}");
            }
        }
    }

    [Fact]
    public async Task Scripts_use_the_shared_storage_keys_and_json_accept()
    {
        var theme = await _http.GetStringAsync("/js/theme.js");
        var seats = await _http.GetStringAsync("/js/seats.js");
        var site = await _http.GetStringAsync("/js/site.js");

        Assert.Contains("localStorage.getItem(\"ie.theme\")", theme);
        Assert.Contains("localStorage.setItem(\"ie.theme\"", theme);
        Assert.Contains("aria-pressed", theme);
        Assert.Contains("sessionStorage", seats);
        Assert.Contains("\"Idempotency-Key\": hold.key", seats);
        Assert.Contains("Accept: \"application/json\"", seats);
        Assert.Contains("aria-expanded", site);
    }

    private static HashSet<string> Keys(string js, string locale)
    {
        var block = Regex.Match(js, $@"const {locale} = \{{(?<body>.*?)\n  \}};", RegexOptions.Singleline);
        Assert.True(block.Success, $"no {locale} dictionary");
        return DictionaryKey().Matches(block.Groups["body"].Value).Select(m => m.Groups["key"].Value).ToHashSet();
    }

    [GeneratedRegex(@"^\s*""(?<key>[a-zA-Z0-9.]+)"":", RegexOptions.Multiline)]
    private static partial Regex DictionaryKey();

    [GeneratedRegex(@"data-i18n(?:-aria-label)?=""(?<key>[^""]+)""")]
    private static partial Regex PageKey();

    private Task<HttpResponseMessage> GetAsync(string path, string? accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }
        return _http.SendAsync(request);
    }

    private async Task<string> PageAsync(string path)
    {
        var response = await GetAsync(path, "text/html");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task SeedAsync(string eventId) =>
        (await _http.PutAsJsonAsync($"/events/{eventId}", new { rows = 2, seatsPerRow = 3 })).EnsureSuccessStatusCode();
}
