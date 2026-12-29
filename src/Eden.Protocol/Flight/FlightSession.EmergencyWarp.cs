using Eden.Gameplay.Combat;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Tournaments;

namespace Eden.Protocol.Flight;

internal sealed partial class FlightSession
{
    private SpacePosition? _emergencyReturnPoint = emergencyReturn;
    private int? _emergencyReturnReadyStamp;
    private bool _emergencyReturnInFlight;
    internal bool ReturningFromEmergencyWarp => _emergencyReturnPoint is not null;

    private EmergencyWarpCourse? PlanEmergencyDeparture()
    {
        if (
            !InBallpark
            || _destroying
            || ReturningFromEmergencyWarp
            || InWarp
            || Pilot.Position is not { } origin
            || Pilot.Flight.WarpSpeed <= 0
            || Pilot.Flight.MaxSpeed <= 0
            || _travel.Gate is not null
            || Translocating
            || AbyssalRules.IsSystem(Pilot.SystemId)
            || TournamentRestricts(TournamentRestrictions.Warp)
            || CapitalModuleActive
            || SkyhookRaidLinkActive
            || ess?.Site(Pilot.SystemId) is { } field && origin.DistanceTo(field.Bank.Position) <= EssRules.InhibitionRadius
        )
        {
            return null;
        }
        RefreshTackle(force: true);
        long now = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        if (ModuleEffects.WarpBlocked || SpatialStatus.FieldScrambledUntil > now)
        {
            return null;
        }
        double height = 2 * Random.Shared.NextDouble() - 1;
        double angle = Math.Tau * Random.Shared.NextDouble();
        double ring = Math.Sqrt(1 - height * height);
        var direction = new SpacePosition(ring * Math.Cos(angle), height, ring * Math.Sin(angle));
        var destination = origin + direction * EmergencyWarpCourse.EscapeDistance;
        if (interdiction?.Resolve(Pilot.ShipId, Pilot.SystemId, origin, destination, now) is { } outcome)
        {
            if (outcome.Blocked)
            {
                return null;
            }
            destination = outcome.Destination;
        }
        return origin.DistanceTo(destination) >= NavigationDefinitions.MinimumWarpDistance + Pilot.Flight.ShipRadius
            ? new(origin, destination, now, Pilot.Flight.WarpSpeed, Math.Min(Pilot.Flight.MaxSpeed / 2, 100))
            : null;
    }

    internal void StartEmergencyReturn()
    {
        if (
            _emergencyReturnPoint is not { } returnPoint
            || _emergencyReturnInFlight
            || Pilot.Position is not { } origin
            || !InBallpark
            || _emergencyReturnReadyStamp is not int ready
            || Stamp <= ready
        )
        {
            return;
        }
        SpacePosition destination;
        try
        {
            // A return from off grid uses the same deadspace entrance as other coordinate warps.
            destination = DeadspaceDestination(returnPoint, preserveEntrancePoint: true);
        }
        catch (InvalidDataException)
        {
            // An immediate reconnect can still be inside the grid where the escape began.
            CompleteEmergencyReturn();
            return;
        }
        if (
            !_navigation.StartWarpPoint(
                Pilot.ShipId,
                Pilot.Flight,
                origin,
                destination,
                0,
                0,
                _simulatedStamp,
                destination,
                stopAtDestination: true
            )
        )
        {
            CompleteEmergencyReturn();
            return;
        }
        _emergencyReturnInFlight = true;
        ReleaseTether();
        var contact = CreateContact();
        ApplyCourse(contact);
        WarpEffect(Pilot.ShipId, true);
        space.Publish(contact);
        PublishMotion();
    }

    private void CompleteEmergencyReturn()
    {
        crimewatch?.CompleteEmergencyReturn(Pilot.PilotId, Pilot.ShipId);
        _emergencyReturnInFlight = false;
        _emergencyReturnPoint = null;
        _emergencyReturnReadyStamp = null;
    }
}
