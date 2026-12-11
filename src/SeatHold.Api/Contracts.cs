using SeatHold.Core;

namespace SeatHold.Api;

public sealed record CreateEventRequest(int Rows, int SeatsPerRow);

public sealed record CreateEventResponse(string EventId, int Created, int Total);

public sealed record HoldRequest(IReadOnlyList<string>? Seats);

public sealed record HoldResponse(string HoldId, string EventId, IReadOnlyList<string> Seats, DateTimeOffset ExpiresAt);

public sealed record OrderResponse(
    string OrderId, string HoldId, string EventId, IReadOnlyList<string> Seats, DateTimeOffset ConfirmedAt);

public sealed record SeatView(string Seat, SeatStatus Status, DateTimeOffset? HoldExpiresAt);

public sealed record SeatMapResponse(string EventId, int Available, int Held, int Sold, IReadOnlyList<SeatView> Seats);

public sealed record ApiError(string Error, string Message, IReadOnlyList<string>? Seats = null);
