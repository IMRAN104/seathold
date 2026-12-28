using System.Globalization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;
using SeatHold.Core;

namespace SeatHold.Api;

/// <summary>
/// Serves the HTML shells for browsers while every other client keeps the
/// plain-text root and the JSON seat map.
/// </summary>
public static class WebUi
{
    public const string LandingPage = "index.html";
    public const string SeatsPage = "seats.html";
    public const string MaxSeatsPlaceholder = "{{MAX_SEATS}}";
    public const string HoldSecondsPlaceholder = "{{HOLD_SECONDS}}";
    public const string RootText = "SeatHold is up. Try GET /events/{id}/seats\n";

    private const string Html = "text/html";

    public static void MapWebUi(this WebApplication app)
    {
        app.MapGet("/", Root);
        app.MapGet("/events/{eventId}", EventPage);
        // The shells hold placeholders, so never hand them out as raw files.
        app.MapGet("/" + LandingPage, () => Results.Redirect("/"));
        app.MapGet("/" + SeatsPage, () => Results.Redirect("/events/demo/seats"));
    }

    /// <summary>
    /// True when the Accept header names a matching text/html range with a positive quality
    /// that beats the quality of the endpoint's usual type. Absent headers,
    /// */* and ties keep the usual type.
    /// </summary>
    public static bool PrefersHtml(HttpRequest request, string usualType)
    {
        var accept = request.Headers.Accept;
        if (accept.Count == 0 || !MediaTypeHeaderValue.TryParseList(accept, out var ranges))
        {
            return false;
        }

        // Only an explicit text/html range that matches what is served counts; text/html;level=1
        // must not let a */* wildcard pick the page.
        var namesHtml = ranges.Any(r => r.MediaType.Equals(Html, StringComparison.OrdinalIgnoreCase)
            && r.Parameters.All(p => p.Name.Equals("q", StringComparison.OrdinalIgnoreCase) || IsServedParameter(p)));
        return namesHtml && Quality(ranges, Html) > Quality(ranges, usualType);
    }

    // RFC 9110 section 12.5.1: the most specific matching range decides the quality.
    // Media-type parameters count: text/html;level=1 does not match the plain text/html
    // these endpoints serve, but it is more specific than text/html when it does match.
    // Every representation here is sent with charset=utf-8, the only parameter honored.
    public static double Quality(IList<MediaTypeHeaderValue> ranges, string mediaType)
    {
        var slash = mediaType.IndexOf('/');
        var type = mediaType[..slash];
        var subType = mediaType[(slash + 1)..];
        var best = 0.0;
        var bestSpecificity = -1;
        foreach (var range in ranges)
        {
            int specificity;
            if (range.MatchesAllTypes)
            {
                specificity = 0;
            }
            else if (!range.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            else if (range.MatchesAllSubTypes)
            {
                specificity = 1;
            }
            else if (range.SubType.Equals(subType, StringComparison.OrdinalIgnoreCase))
            {
                specificity = 2;
            }
            else
            {
                continue;
            }

            var parameters = 0;
            var parametersMatch = true;
            foreach (var parameter in range.Parameters)
            {
                if (parameter.Name.Equals("q", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                parameters++;
                parametersMatch &= IsServedParameter(parameter);
            }
            if (!parametersMatch)
            {
                continue;
            }
            specificity = specificity * 100 + parameters;

            var quality = range.Quality ?? 1.0;
            if (specificity > bestSpecificity)
            {
                bestSpecificity = specificity;
                best = quality;
            }
            else if (specificity == bestSpecificity)
            {
                best = Math.Max(best, quality);
            }
        }
        return best;
    }

    private static bool IsServedParameter(NameValueHeaderValue parameter) =>
        parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)
        && HeaderUtilities.RemoveQuotes(parameter.Value).Equals("utf-8", StringComparison.OrdinalIgnoreCase);

    public static void AddVaryAccept(HttpResponse response) => response.Headers.Append(HeaderNames.Vary, "Accept");

    /// <summary>Reads a shell from wwwroot and fills in the effective hold settings.</summary>
    public static IResult Page(HttpContext context, string fileName)
    {
        var env = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var options = context.RequestServices.GetRequiredService<SeatHoldOptions>();
        var file = env.WebRootFileProvider.GetFileInfo(fileName);
        if (!file.Exists)
        {
            throw new FileNotFoundException($"wwwroot/{fileName} is missing from the build output", fileName);
        }

        using var stream = file.CreateReadStream();
        using var reader = new StreamReader(stream);
        var html = Fill(reader.ReadToEnd(), options);
        context.Response.Headers.CacheControl = "no-cache";
        return Results.Content(html, "text/html; charset=utf-8");
    }

    public static string Fill(string template, SeatHoldOptions options) =>
        template
            .Replace(MaxSeatsPlaceholder, options.MaxSeatsPerHold.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace(HoldSecondsPlaceholder,
                ((long)Math.Ceiling(options.HoldDuration.TotalSeconds)).ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal);

    // The shells are never served from here; CSS, JS and the favicon are not
    // fingerprinted, so they get a short cache. The fonts never change.
    public static void SetCacheHeaders(StaticFileResponseContext context)
    {
        var path = context.File.Name;
        context.Context.Response.Headers.CacheControl =
            path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "no-cache"
            : path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ? "public, max-age=31536000, immutable"
            : "public, max-age=3600";
    }

    private static IResult Root(HttpContext context)
    {
        AddVaryAccept(context.Response);
        return PrefersHtml(context.Request, "text/plain") ? Page(context, LandingPage) : Results.Text(RootText);
    }

    // GET /events/{id} has no API meaning (PUT seeds an event), so browsers
    // land on the seat map and everyone else keeps the old 405.
    private static IResult EventPage(string eventId, HttpContext context)
    {
        AddVaryAccept(context.Response);
        if (PrefersHtml(context.Request, "application/json"))
        {
            return Results.Redirect($"/events/{Uri.EscapeDataString(eventId)}/seats");
        }

        context.Response.Headers.Allow = "PUT";
        return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
    }
}
