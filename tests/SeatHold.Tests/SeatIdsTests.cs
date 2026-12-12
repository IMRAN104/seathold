using SeatHold.Core;

namespace SeatHold.Tests;

public sealed class SeatIdsTests
{
    [Theory]
    [InlineData("A-1", true)]
    [InlineData("AB-120", true)]
    [InlineData("a-1", false)]
    [InlineData("A-0", false)]
    [InlineData("A1", false)]
    [InlineData("ABC-1", false)]
    [InlineData("A-1000", false)]
    [InlineData("A-1\n", false)]
    public void Recognises_seat_ids(string id, bool valid) => Assert.Equal(valid, SeatIds.IsValid(id));

    [Theory]
    [InlineData("gig", true)]
    [InlineData("show_2026-1", true)]
    [InlineData("gig\n", false)]
    [InlineData("no spaces", false)]
    [InlineData("", false)]
    public void Recognises_event_ids(string id, bool valid) => Assert.Equal(valid, SeatIds.IsValidEventId(id));

    [Fact]
    public void Rows_go_past_z_into_two_letters()
    {
        Assert.Equal("Z-1", SeatIds.Make(25, 1));
        Assert.Equal("AA-1", SeatIds.Make(26, 1));
        Assert.Equal("AB-3", SeatIds.Make(27, 3));
    }

    [Fact]
    public void Sorts_like_a_seating_chart()
    {
        string[] ids = ["B-1", "A-10", "AA-1", "A-2", "Z-3"];

        var sorted = ids.OrderBy(x => x, SeatIds.Order).ToArray();

        Assert.Equal(["A-2", "A-10", "B-1", "Z-3", "AA-1"], sorted);
    }

    [Fact]
    public void Event_id_and_idempotency_key_length_boundaries()
    {
        Assert.Equal(64, SeatIds.MaxEventIdLength);
        Assert.True(SeatIds.IsValidEventId(new string('a', SeatIds.MaxEventIdLength)));
        Assert.False(SeatIds.IsValidEventId(new string('a', SeatIds.MaxEventIdLength + 1)));

        Assert.True(HoldRequestRules.IsValidIdempotencyKey(new string('k', 128)));
        Assert.False(HoldRequestRules.IsValidIdempotencyKey(new string('k', 129)));
        Assert.False(HoldRequestRules.IsValidIdempotencyKey("   "));
        Assert.False(HoldRequestRules.IsValidIdempotencyKey(null));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(702, 1)]
    [InlineData(0, 0)]
    [InlineData(0, 1000)]
    public void Make_rejects_out_of_range_row_or_seat_number(int rowIndex, int number) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SeatIds.Make(rowIndex, number));

    [Fact]
    public void Make_accepts_upper_bounds() =>
        Assert.Equal("ZZ-999", SeatIds.Make(701, 999));

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(703, 1)]
    [InlineData(1, -1)]
    [InlineData(1, 1000)]
    public void Grid_rejects_out_of_range_dimensions(int rows, int seatsPerRow) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => SeatIds.Grid(rows, seatsPerRow));

    [Theory]
    [InlineData("A1")]
    [InlineData("-1")]
    [InlineData("A-")]
    public void RowOf_and_NumberOf_reject_missing_or_edge_dash(string badId)
    {
        Assert.Throws<ArgumentException>(() => SeatIds.RowOf(badId));
        Assert.Throws<ArgumentException>(() => SeatIds.NumberOf(badId));
    }

    [Fact]
    public void NumberOf_rejects_non_numeric_suffix() =>
        Assert.Throws<ArgumentException>(() => SeatIds.NumberOf("A-abc"));
}
