using System.Globalization;
using Amazon.DynamoDBv2.Model;
using SeatHold.Core;

namespace SeatHold.DynamoDb;

// Everything lives in one table:
//
//   PK                 SK              what
//   EVENT#<eventId>    SEAT#<A-12>     one seat: status, holdId, holdExpiresAt, version
//   HOLD#<holdId>      HOLD            the hold: eventId, seats, expiresAt, state, idempotencyKey (set on confirm), ttl
//   ORDER#<key>        ORDER           the order, keyed by the client's idempotency key
//
// Seats of one event share a partition so the seat map is one logical Query (paginated).
internal static class Items
{
    public const string EventPrefix = "EVENT#";
    public const string SeatPrefix = "SEAT#";
    public const string HoldPrefix = "HOLD#";
    public const string OrderPrefix = "ORDER#";

    public const string Available = "AVAILABLE";
    public const string Held = "HELD";
    public const string Sold = "SOLD";
    public const string Active = "ACTIVE";
    public const string Confirmed = "CONFIRMED";

    // Hold rows outlive their expiry by a day so a late confirm still gets
    // "expired" instead of "not found". TTL removes them some time after that.
    public static readonly TimeSpan HoldRecordGrace = TimeSpan.FromDays(1);

    public static Dictionary<string, AttributeValue> SeatKey(string eventId, string seatId) => new()
    {
        ["PK"] = S($"{EventPrefix}{eventId}"),
        ["SK"] = S($"{SeatPrefix}{seatId}"),
    };

    public static Dictionary<string, AttributeValue> HoldKey(string holdId) => new()
    {
        ["PK"] = S($"{HoldPrefix}{holdId}"),
        ["SK"] = S("HOLD"),
    };

    public static Dictionary<string, AttributeValue> OrderKey(string idempotencyKey) => new()
    {
        ["PK"] = S($"{OrderPrefix}{idempotencyKey}"),
        ["SK"] = S("ORDER"),
    };

    public static Dictionary<string, AttributeValue> NewSeat(string eventId, string seatId)
    {
        var item = SeatKey(eventId, seatId);
        item["status"] = S(Available);
        item["version"] = N(0);
        return item;
    }

    public static Dictionary<string, AttributeValue> NewHold(Hold hold)
    {
        var item = HoldKey(hold.HoldId);
        item["eventId"] = S(hold.EventId);
        item["seats"] = new AttributeValue { L = hold.SeatIds.Select(S).ToList() };
        item["expiresAt"] = N(hold.ExpiresAt.ToUnixTimeMilliseconds());
        item["state"] = S(Active);
        item["ttl"] = N((hold.ExpiresAt + HoldRecordGrace).ToUnixTimeSeconds());
        return item;
    }

    public static Dictionary<string, AttributeValue> NewOrder(Order order)
    {
        var item = OrderKey(order.IdempotencyKey);
        item["orderId"] = S(order.OrderId);
        item["holdId"] = S(order.HoldId);
        item["eventId"] = S(order.EventId);
        item["seats"] = new AttributeValue { L = order.SeatIds.Select(S).ToList() };
        item["confirmedAt"] = N(order.ConfirmedAt.ToUnixTimeMilliseconds());
        return item;
    }

    public static Seat ToSeat(Dictionary<string, AttributeValue> item)
    {
        var eventId = StripPrefix(RequireString(item, "PK"), EventPrefix, "PK");
        var seatId = StripPrefix(RequireString(item, "SK"), SeatPrefix, "SK");
        var status = RequireString(item, "status") switch
        {
            Available => SeatStatus.Available,
            Held => SeatStatus.Held,
            Sold => SeatStatus.Sold,
            var other => throw new InvalidDataException($"seat {eventId}/{seatId} has status '{other}'"),
        };
        var holdExpiresAt = status == SeatStatus.Held
            ? Time(Require(item, "holdExpiresAt"), "holdExpiresAt")
            : item.TryGetValue("holdExpiresAt", out var e) ? Time(e, "holdExpiresAt") : (DateTimeOffset?)null;
        return new Seat(eventId, seatId, status,
            item.TryGetValue("holdId", out var h) ? h.S : null,
            holdExpiresAt,
            Long(Require(item, "version"), "version"));
    }

    public static Hold ToHold(Dictionary<string, AttributeValue> item)
    {
        var holdId = StripPrefix(RequireString(item, "PK"), HoldPrefix, "PK");
        var state = RequireString(item, "state") switch
        {
            Active => HoldState.Active,
            Confirmed => HoldState.Confirmed,
            var other => throw new InvalidDataException($"hold {holdId} has state '{other}'"),
        };
        return new Hold(
            holdId,
            RequireString(item, "eventId"),
            Strings(Require(item, "seats"), "seats"),
            Time(Require(item, "expiresAt"), "expiresAt"),
            state,
            item.TryGetValue("idempotencyKey", out var k) ? k.S : null);
    }

    public static Order ToOrder(Dictionary<string, AttributeValue> item) => new(
        RequireString(item, "orderId"),
        StripPrefix(RequireString(item, "PK"), OrderPrefix, "PK"),
        RequireString(item, "holdId"),
        RequireString(item, "eventId"),
        Strings(Require(item, "seats"), "seats"),
        Time(Require(item, "confirmedAt"), "confirmedAt"));

    public static AttributeValue S(string value) => new() { S = value };

    public static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    public static AttributeValue Millis(DateTimeOffset at) => N(at.ToUnixTimeMilliseconds());

    private static AttributeValue Require(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var value)
            ? value
            : throw new InvalidDataException($"DynamoDB item is missing attribute '{name}'");

    private static string RequireString(Dictionary<string, AttributeValue> item, string name) =>
        Require(item, name).S ?? throw new InvalidDataException($"DynamoDB attribute '{name}' is not a string");

    private static string StripPrefix(string value, string prefix, string name) =>
        value.StartsWith(prefix, StringComparison.Ordinal)
            ? value[prefix.Length..]
            : throw new InvalidDataException($"DynamoDB attribute '{name}' value '{value}' does not start with '{prefix}'");

    private static long Long(AttributeValue value, string name) =>
        long.TryParse(value.N, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidDataException($"DynamoDB attribute '{name}' is not an integer");

    private static DateTimeOffset Time(AttributeValue value, string name) =>
        DateTimeOffset.FromUnixTimeMilliseconds(Long(value, name));

    private static IReadOnlyList<string> Strings(AttributeValue value, string name) =>
        value.L is { } list
            ? Array.AsReadOnly(list.Select(v => v.S ?? throw new InvalidDataException($"DynamoDB list '{name}' contains a non-string entry")).ToArray())
            : throw new InvalidDataException($"DynamoDB attribute '{name}' is not a list");
}
