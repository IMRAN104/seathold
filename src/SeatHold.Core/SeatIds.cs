using System.Globalization;
using System.Text.RegularExpressions;

namespace SeatHold.Core;

/// <summary>Seat ids look like "C-14": one or two row letters, a dash, a seat number.</summary>
public static partial class SeatIds
{
    public const int MaxEventIdLength = 64;
    private const int MaxRows = 26 * 27;
    private const int MaxSeatNumber = 999;

    [GeneratedRegex(@"^(?<row>[A-Z]{1,2})-(?<num>[1-9][0-9]{0,2})\z")]
    private static partial Regex Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\z")]
    private static partial Regex EventPattern();

    public static bool IsValid(string? seatId) => seatId is not null && Pattern().IsMatch(seatId);

    public static bool IsValidEventId(string? eventId) =>
        eventId is { Length: > 0 and <= MaxEventIdLength } && EventPattern().IsMatch(eventId);

    public static string Make(int rowIndex, int number)
    {
        if (number is < 1 or > MaxSeatNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(number), number, $"seat number must be 1 to {MaxSeatNumber}");
        }
        return $"{RowName(rowIndex)}-{number}";
    }

    /// <summary>A rectangular hall: rows A, B, C... each with seats 1..seatsPerRow.</summary>
    public static IReadOnlyList<string> Grid(int rows, int seatsPerRow)
    {
        if (rows is < 0 or > MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(rows), rows, $"rows must be 0 to {MaxRows}");
        }
        if (seatsPerRow is < 0 or > MaxSeatNumber)
        {
            throw new ArgumentOutOfRangeException(nameof(seatsPerRow), seatsPerRow, $"seatsPerRow must be 0 to {MaxSeatNumber}");
        }

        var ids = new List<string>(rows * seatsPerRow);
        for (var r = 0; r < rows; r++)
        {
            for (var n = 1; n <= seatsPerRow; n++)
            {
                ids.Add(Make(r, n));
            }
        }
        return ids;
    }

    // Only called on ids that already passed IsValid, so a plain split is
    // enough. The seat map sorts with these on every read, so no regex here.
    public static string RowOf(string seatId) => seatId[..DashIndex(seatId)];

    public static int NumberOf(string seatId)
    {
        var dash = DashIndex(seatId);
        return int.TryParse(seatId.AsSpan(dash + 1), CultureInfo.InvariantCulture, out var num)
            ? num
            : throw new ArgumentException($"'{seatId}' is not a seat id", nameof(seatId));
    }

    private static int DashIndex(string seatId)
    {
        ArgumentNullException.ThrowIfNull(seatId);
        var dash = seatId.IndexOf('-');
        if (dash <= 0 || dash == seatId.Length - 1)
        {
            throw new ArgumentException($"'{seatId}' is not a seat id", nameof(seatId));
        }
        return dash;
    }

    // Sort so A-2 comes before A-10, and row Z before row AA.
    public static IComparer<string> Order { get; } = Comparer<string>.Create((a, b) =>
    {
        var ra = RowOf(a);
        var rb = RowOf(b);
        var byRow = ra.Length != rb.Length ? ra.Length.CompareTo(rb.Length) : string.CompareOrdinal(ra, rb);
        return byRow != 0 ? byRow : NumberOf(a).CompareTo(NumberOf(b));
    });

    private static string RowName(int index)
    {
        if (index is < 0 or >= MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "row index has to fit in two letters");
        }
        return index < 26
            ? ((char)('A' + index)).ToString()
            : $"{(char)('A' + index / 26 - 1)}{(char)('A' + index % 26)}";
    }
}

public static class HoldRequestRules
{
    public const int MaxIdempotencyKeyLength = 128;
    public const int MaxHoldIdLength = 128;

    // Hold ids are 32-char GUIDs; bounding length keeps DynamoDB partition keys
    // well below its 2048-byte limit when callers pass arbitrary ids.
    public static bool IsValidHoldId(string? holdId) =>
        !string.IsNullOrEmpty(holdId) && holdId.Length <= MaxHoldIdLength;

    // Payment providers send keys of all shapes; we only care that they are
    // short enough to sit in a DynamoDB key comfortably.
    public static bool IsValidIdempotencyKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= MaxIdempotencyKeyLength;

    public static void CheckEventId(string? eventId, string paramName = "eventId")
    {
        if (!SeatIds.IsValidEventId(eventId))
        {
            throw new ArgumentException($"'{eventId}' is not a usable event id", paramName);
        }
    }

    public static void CheckIdempotencyKey(string? key, string paramName = "idempotencyKey")
    {
        if (!IsValidIdempotencyKey(key))
        {
            throw new ArgumentException($"idempotency key must be 1 to {MaxIdempotencyKeyLength} characters", paramName);
        }
    }

    public static void CheckSeedSeatIds(IReadOnlyList<string>? seatIds, string paramName = "seatIds")
    {
        ArgumentNullException.ThrowIfNull(seatIds, paramName);
        // Check the whole list first so a bad id leaves nothing half created.
        foreach (var seatId in seatIds)
        {
            // JSON or a caller can slip a null in despite the annotation.
            if (!SeatIds.IsValid(seatId))
            {
                throw new ArgumentException($"'{seatId}' is not a seat id", paramName);
            }
        }
    }

    /// <summary>Returns a reason the seat list cannot be held, or null if it is fine.</summary>
    public static string? Problem(IReadOnlyList<string>? seatIds, int maxSeats)
    {
        if (seatIds is null || seatIds.Count == 0)
        {
            return "ask for at least one seat";
        }
        if (seatIds.Count > maxSeats)
        {
            return $"at most {maxSeats} seats per hold";
        }
        // JSON can hand us nulls inside the list despite the annotation.
        foreach (var seat in seatIds)
        {
            if (seat is null || !SeatIds.IsValid(seat))
            {
                return $"'{seat}' is not a seat id, expected something like C-14";
            }
        }
        if (seatIds.Distinct(StringComparer.Ordinal).Count() != seatIds.Count)
        {
            return "the same seat is listed twice";
        }
        return null;
    }
}
