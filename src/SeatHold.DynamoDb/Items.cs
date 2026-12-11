using System.Globalization;
using Amazon.DynamoDBv2.Model;
using SeatHold.Core;

namespace SeatHold.DynamoDb;

// Everything lives in one table:
//
//   PK                 SK              what
//   EVENT#<eventId>    SEAT#<A-12>     one seat: status, holdId, holdExpiresAt, version
//   HOLD#<holdId>      HOLD            the hold: eventId, seats, expiresAt, state, ttl
//   ORDER#<key>        ORDER           the order, keyed by the client's idempotency key
//
// Seats of one event share a partition so the seat map is a single Query.
internal static class Items
{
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
        ["PK"] = S($"EVENT#{eventId}"),
        ["SK"] = S($"SEAT#{seatId}"),
    };

    public static Dictionary<string, AttributeValue> HoldKey(string holdId) => new()
    {
        ["PK"] = S($"HOLD#{holdId}"),
        ["SK"] = S("HOLD"),
    };

    public static Dictionary<string, AttributeValue> OrderKey(string idempotencyKey) => new()
    {
        ["PK"] = S($"ORDER#{idempotencyKey}"),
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
        var eventId = item["PK"].S["EVENT#".Length..];
        var seatId = item["SK"].S["SEAT#".Length..];
        var status = item["status"].S switch
        {
            Available => SeatStatus.Available,
            Held => SeatStatus.Held,
            Sold => SeatStatus.Sold,
            var other => throw new InvalidDataException($"seat {eventId}/{seatId} has status '{other}'"),
        };
        return new Seat(eventId, seatId, status,
            item.TryGetValue("holdId", out var h) ? h.S : null,
            item.TryGetValue("holdExpiresAt", out var e) ? Time(e) : null,
            Long(item["version"]));
    }

    public static Hold ToHold(Dictionary<string, AttributeValue> item) => new(
        item["PK"].S["HOLD#".Length..],
        item["eventId"].S,
        Strings(item["seats"]),
        Time(item["expiresAt"]),
        item["state"].S == Confirmed ? HoldState.Confirmed : HoldState.Active,
        item.TryGetValue("idempotencyKey", out var k) ? k.S : null);

    public static Order ToOrder(Dictionary<string, AttributeValue> item) => new(
        item["orderId"].S,
        item["PK"].S["ORDER#".Length..],
        item["holdId"].S,
        item["eventId"].S,
        Strings(item["seats"]),
        Time(item["confirmedAt"]));

    public static AttributeValue S(string value) => new() { S = value };

    public static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    public static AttributeValue Millis(DateTimeOffset at) => N(at.ToUnixTimeMilliseconds());

    private static long Long(AttributeValue value) => long.Parse(value.N, CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(AttributeValue value) => DateTimeOffset.FromUnixTimeMilliseconds(Long(value));

    private static IReadOnlyList<string> Strings(AttributeValue value) => value.L.Select(v => v.S).ToList();
}
