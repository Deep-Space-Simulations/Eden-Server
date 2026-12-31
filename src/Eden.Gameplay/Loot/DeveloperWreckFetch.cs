using Eden.Gameplay.Flight;
using Eden.Gameplay.Information;

namespace Eden.Gameplay.Loot;

public sealed record DeveloperWreckFetchRequest(long PilotId, long ShipId, int SystemId, long WreckId, SpacePosition ShipPosition);

public interface IPilotDeveloperWrecks
{
    void Fetch(DeveloperWreckFetchRequest request);
}

public static class DeveloperWreckFetchRules
{
    public static SpacePosition Destination(SpacePosition wreckPosition, double wreckRadius, SpacePosition shipPosition, double shipRadius)
    {
        if (
            !Finite(wreckPosition)
            || !Finite(shipPosition)
            || !double.IsFinite(wreckRadius)
            || wreckRadius < 0
            || !double.IsFinite(shipRadius)
            || shipRadius < 0
        )
        {
            throw new InvalidDataException("Invalid wreck fetch geometry.");
        }

        var direction = (wreckPosition - shipPosition).Unit;
        if (direction == SpacePosition.Zero)
        {
            direction = new(1, 0, 0);
        }

        double stopDistance = InformationRules.TractorStopDistance + wreckRadius + shipRadius;
        var destination = shipPosition + direction * stopDistance;
        if (!double.IsFinite(stopDistance) || !Finite(destination))
        {
            throw new InvalidDataException("Invalid wreck fetch destination.");
        }
        return destination;
    }

    private static bool Finite(SpacePosition position) =>
        double.IsFinite(position.X) && double.IsFinite(position.Y) && double.IsFinite(position.Z);
}
