using Eden.Gameplay.Flight;
using Eden.Gameplay.Information;
using Eden.Gameplay.Loot;

namespace Eden.Protocol.Tests.Loot;

public sealed class WreckFetchRulesTests
{
    [Fact]
    public void DestinationPreservesDirectionAndIncludesBothRadii()
    {
        SpacePosition ship = new(100, 200, 300);
        SpacePosition wreck = ship + new SpacePosition(0, 0, 1000);
        const double wreckRadius = 25;
        const double shipRadius = 75;
        double stopDistance = InformationRules.TractorStopDistance + wreckRadius + shipRadius;

        var destination = DeveloperWreckFetchRules.Destination(wreck, wreckRadius, ship, shipRadius);

        Assert.Equal(ship + new SpacePosition(0, 0, stopDistance), destination);
        Assert.Equal(stopDistance, destination.DistanceTo(ship), 8);
    }

    [Fact]
    public void DestinationUsesPositiveXWhenWreckAndShipAreCoLocated()
    {
        SpacePosition ship = new(100, 200, 300);
        const double wreckRadius = 25;
        const double shipRadius = 75;
        double stopDistance = InformationRules.TractorStopDistance + wreckRadius + shipRadius;

        var destination = DeveloperWreckFetchRules.Destination(ship, wreckRadius, ship, shipRadius);

        Assert.Equal(ship + new SpacePosition(stopDistance, 0, 0), destination);
    }

    [Fact]
    public void DestinationRejectsInvalidRadii()
    {
        Assert.Throws<InvalidDataException>(() =>
            DeveloperWreckFetchRules.Destination(SpacePosition.Zero, double.NaN, SpacePosition.Zero, 0)
        );
    }
}
