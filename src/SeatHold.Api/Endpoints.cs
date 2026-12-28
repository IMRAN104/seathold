using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using SeatHold.Core;

namespace SeatHold.Api;

public static class Endpoints
{
    public const string IdempotencyHeader = "Idempotency-Key";
    private const int MaxRows = 52;
    private const int MaxSeatsPerRow = 200;

    public static void UseApiErrorHandler(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SeatHold.Api");
        app.Use(async (context, next) =>
        {
            try
            {
                await next();
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // Client disconnected before the response finished.
            }
            catch (BadHttpRequestException bad) when (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = bad.StatusCode;
                await context.Response.WriteAsJsonAsync(new ApiError("bad_request", "malformed request"));
            }
            catch (Exception ex) when (!context.Response.HasStarted)
            {
                logger.LogError(ex, "Unhandled error serving {Method} {Path}", context.Request.Method, context.Request.Path);
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new ApiError("internal_error", "unexpected server error"));
            }
        });
    }

    public static void MapSeatHold(this WebApplication app)
    {
        var api = app.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (SeatStoreBusyException)
            {
                // Nothing was written, so a retry is safe.
                context.HttpContext.Response.Headers.RetryAfter = "1";
                return Error(503, "busy", "these seats are in the middle of other writes, try again");
            }
        });

        api.MapPut("/events/{eventId}", CreateEvent);
        api.MapPost("/events/{eventId}/holds", PlaceHold);
        api.MapPost("/holds/{holdId}/confirm", Confirm);
        api.MapDelete("/holds/{holdId}", Release);
        api.MapGet("/events/{eventId}/seats", SeatMap);
    }

    // Setup endpoint: seeds an event's seating grid.
    private static async Task<IResult> CreateEvent(string eventId, CreateEventRequest body, ISeatStore store, CancellationToken ct)
    {
        if (!SeatIds.IsValidEventId(eventId))
        {
            return BadEventId();
        }
        // Cap a single HTTP seed request at 10,400 seats (rows A-Z and AA-AZ,
        // up to 200 per row), well within SeatIds's 702-row two-letter range.
        if (body.Rows is < 1 or > MaxRows || body.SeatsPerRow is < 1 or > MaxSeatsPerRow)
        {
            return Error(400, "bad_layout", $"rows must be 1 to {MaxRows} and seatsPerRow 1 to {MaxSeatsPerRow}");
        }

        var seats = SeatIds.Grid(body.Rows, body.SeatsPerRow);
        var created = await store.CreateSeatsAsync(eventId, seats, ct);
        return Results.Ok(new CreateEventResponse(eventId, created, seats.Count));
    }

    private static async Task<IResult> PlaceHold(
        string eventId, HoldRequest body, ISeatStore store, SeatHoldOptions options, CancellationToken ct)
    {
        if (!SeatIds.IsValidEventId(eventId))
        {
            return BadEventId();
        }
        if (HoldRequestRules.Problem(body.Seats, options.MaxSeatsPerHold) is { } problem)
        {
            return Error(400, "bad_seats", problem);
        }

        var result = await store.TryHoldAsync(eventId, body.Seats!, ct);
        return result.Outcome switch
        {
            HoldOutcome.Held => Results.Created($"/holds/{result.Hold!.HoldId}", ToResponse(result.Hold)),
            HoldOutcome.SeatsTaken => Error(409, "seats_taken", "someone else has these seats", result.FailedSeats),
            HoldOutcome.UnknownSeats => Error(404, "unknown_seats", "these seats do not exist for this event", result.FailedSeats),
            _ => throw new UnreachableException($"Unexpected hold outcome: {result.Outcome}"),
        };
    }

    private static async Task<IResult> Confirm(
        string holdId, [FromHeader(Name = IdempotencyHeader)] string? key, HttpResponse response, ISeatStore store, CancellationToken ct)
    {
        if (!HoldRequestRules.IsValidIdempotencyKey(key))
        {
            return Error(400, "missing_idempotency_key",
                $"send an {IdempotencyHeader} header, 1 to {HoldRequestRules.MaxIdempotencyKeyLength} characters");
        }

        var result = await store.ConfirmAsync(holdId, key!, ct);
        switch (result.Outcome)
        {
            case ConfirmOutcome.Confirmed:
                return Results.Ok(ToResponse(result.Order!));
            case ConfirmOutcome.AlreadyConfirmed:
                response.Headers["Idempotent-Replayed"] = "true";
                return Results.Ok(ToResponse(result.Order!));
            case ConfirmOutcome.HoldNotFound:
                return Error(404, "hold_not_found", "no such hold, or it was released");
            case ConfirmOutcome.HoldExpired:
                return Error(410, "hold_expired", "the hold ran out before payment came through");
            case ConfirmOutcome.KeyReused:
                return Error(409, "key_reused", "this idempotency key already paid for a different hold");
            case ConfirmOutcome.ConfirmedWithOtherKey:
                return Error(409, "already_confirmed", "this hold was already confirmed with another idempotency key");
            default:
                throw new UnreachableException($"Unexpected confirm outcome: {result.Outcome}");
        }
    }

    private static async Task<IResult> Release(string holdId, ISeatStore store, CancellationToken ct) =>
        await store.ReleaseAsync(holdId, ct) switch
        {
            ReleaseOutcome.Released => Results.NoContent(),
            ReleaseOutcome.AlreadySold => Error(409, "already_sold", "the seats in this hold are sold"),
            ReleaseOutcome.HoldNotFound => Error(404, "hold_not_found", "no such hold"),
            var outcome => throw new UnreachableException($"Unexpected release outcome: {outcome}"),
        };

    private static async Task<IResult> SeatMap(string eventId, HttpContext http, ISeatStore store, CancellationToken ct)
    {
        WebUi.AddVaryAccept(http.Response);
        if (WebUi.PrefersHtml(http.Request, "application/json"))
        {
            // Unknown and malformed events still get the shell; the page shows the empty state.
            return WebUi.Page(http, WebUi.SeatsPage);
        }
        if (!SeatIds.IsValidEventId(eventId))
        {
            return BadEventId();
        }
        var seats = await store.GetSeatMapAsync(eventId, ct);
        if (seats.Count == 0)
        {
            return Error(404, "event_not_found", "no seats for this event");
        }

        return Results.Ok(new SeatMapResponse(
            eventId,
            seats.Count(s => s.Status == SeatStatus.Available),
            seats.Count(s => s.Status == SeatStatus.Held),
            seats.Count(s => s.Status == SeatStatus.Sold),
            seats.Select(s => new SeatView(s.SeatId, s.Status, s.HoldExpiresAt)).ToList()));
    }

    private static HoldResponse ToResponse(Hold hold) => new(hold.HoldId, hold.EventId, hold.SeatIds, hold.ExpiresAt);

    private static OrderResponse ToResponse(Order order) =>
        new(order.OrderId, order.HoldId, order.EventId, order.SeatIds, order.ConfirmedAt);

    private static IResult BadEventId() =>
        Error(400, "bad_event_id", $"event ids are letters, digits, dash and underscore, up to {SeatIds.MaxEventIdLength}");

    private static IResult Error(int status, string code, string message, IReadOnlyList<string>? seats = null) =>
        Results.Json(new ApiError(code, message, seats), statusCode: status);
}
