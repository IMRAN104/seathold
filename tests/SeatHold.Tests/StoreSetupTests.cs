using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SeatHold.Api;

namespace SeatHold.Tests;

public sealed class StoreSetupTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void Max_seats_outside_1_to_98_stops_startup(int maxSeats)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:MaxSeatsPerHold"] = maxSeats.ToString() }));
        Assert.Contains("MaxSeatsPerHold", error.Message);
    }

    [Fact]
    public void Max_seats_of_98_is_accepted() =>
        Assert.Equal(98, AddStore(new() { ["SeatHold:MaxSeatsPerHold"] = "98" }).MaxSeatsPerHold);

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Hold_seconds_below_1_stops_startup(int seconds)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:HoldSeconds"] = seconds.ToString() }));
        Assert.Contains("HoldSeconds", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Sweep_seconds_below_1_stops_startup(int seconds)
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:SweepSeconds"] = seconds.ToString() }));
        Assert.Contains("SweepSeconds", error.Message);
    }

    [Fact]
    public void Unknown_store_name_stops_startup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(new() { ["SeatHold:Store"] = "Redis" }));
        Assert.Contains("SeatHold:Store", error.Message);
    }

    private static StoreSettings AddStore(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        return new ServiceCollection().AddSeatStore(config);
    }
}
