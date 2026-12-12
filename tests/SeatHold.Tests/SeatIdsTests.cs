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
}
