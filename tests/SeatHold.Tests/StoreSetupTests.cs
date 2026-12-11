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
        var error = Assert.Throws<InvalidOperationException>(() => AddStore(maxSeats));
        Assert.Contains("MaxSeatsPerHold", error.Message);
    }

    [Fact]
    public void Max_seats_of_98_is_accepted() =>
        Assert.Equal(98, AddStore(98).MaxSeatsPerHold);

    private static StoreSettings AddStore(int maxSeats)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SeatHold:MaxSeatsPerHold"] = maxSeats.ToString() })
            .Build();
        return new ServiceCollection().AddSeatStore(config);
    }
}
