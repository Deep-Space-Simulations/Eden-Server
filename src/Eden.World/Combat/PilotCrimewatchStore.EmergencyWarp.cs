using Eden.Data.World.Combat;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Flight;
using Eden.World.Catalog;
using Eden.World.Docking;
using Eden.World.Runtime;
using Eden.World.Runtime.Combat;
using Eden.World.Runtime.Economy;

namespace Eden.World.Combat;

internal sealed partial class PilotCrimewatchStore
{
    private static void SaveEmergencyWarp(WorldAction world, SavedLogoff logoff, EmergencyWarpCourse course)
    {
        var existing = world.Set<SavedEmergencyWarp>().Find(logoff.PilotId);
        // A second disconnect during the return keeps the original return point.
        if (existing?.ShipId == logoff.ShipId && existing.SystemId == logoff.SystemId)
        {
            return;
        }
        var warp = existing ?? world.Add(new SavedEmergencyWarp { PilotId = logoff.PilotId }).Entity;
        warp.ShipId = logoff.ShipId;
        warp.SystemId = logoff.SystemId;
        warp.StartedAt = course.StartedAt;
        warp.Departing = true;
        (warp.OriginX, warp.OriginY, warp.OriginZ) = (course.Origin.X, course.Origin.Y, course.Origin.Z);
        (warp.DestinationX, warp.DestinationY, warp.DestinationZ) = (course.Destination.X, course.Destination.Y, course.Destination.Z);
        warp.WarpSpeed = course.WarpSpeed;
        warp.ExitSpeed = course.ExitSpeed;
    }

    private static EmergencyWarpCourse ReadCourse(SavedEmergencyWarp warp) =>
        new(
            new(warp.OriginX, warp.OriginY, warp.OriginZ),
            new(warp.DestinationX, warp.DestinationY, warp.DestinationZ),
            warp.StartedAt,
            warp.WarpSpeed,
            warp.ExitSpeed
        );

    private static long CombatDeadline(SavedCrimewatch? state) => Math.Max(state?.PvpUntil ?? 0, state?.NpcUntil ?? 0);

    private static long LiveDeadline(LiveCombatRuntime? combat, long pilotId, long deadline) =>
        combat is null ? deadline : combat.DroneLogoffDeadline(pilotId, Math.Max(deadline, combat.NpcTimer(pilotId)?.ExpiresAt ?? 0));

    // Recheck extensions even when selection or an observer races the maintenance tick.
    private long DepartureTime(WorldAction world, SavedEmergencyWarp warp)
    {
        var combat = LiveWorld.Find(database.Path)?.CombatForSystem(warp.SystemId);
        long deadline = CombatDeadline(world.Set<SavedCrimewatch>().Find(warp.PilotId));
        return LiveDeadline(combat, warp.PilotId, Math.Max(warp.StartedAt, deadline));
    }

    private static LoggedOffPilot OfflinePilot(DockedPilot pilot, SavedLogoff logoff, SavedEmergencyWarp? warp, SavedCrimewatch? state)
    {
        if (warp is not { Departing: true } || warp.ShipId != logoff.ShipId || warp.SystemId != logoff.SystemId)
        {
            return new(pilot, logoff.ExpiresAt);
        }
        long start = Math.Max(warp.StartedAt, CombatDeadline(state));
        return new(pilot, Math.Max(logoff.ExpiresAt, start), ReadCourse(warp) with { StartedAt = start });
    }

    private static bool CanResume(WorldAction world, SavedEmergencyWarp warp) =>
        world.Pilots.Find(warp.PilotId)?.ActiveShipId == warp.ShipId
        && world.Set<ShipLoss>().Find(warp.ShipId) is null
        && world.Positions.Find(warp.ShipId) is { } position
        && (position.SystemId is null || position.SystemId == warp.SystemId);

    private EmergencyWarpResume? ResumeEmergencyWarp(WorldAction world, long pilotId)
    {
        if (world.Set<SavedEmergencyWarp>().Find(pilotId) is not { } warp)
        {
            return null;
        }
        if (!CanResume(world, warp))
        {
            world.Remove(warp);
            return null;
        }
        var saved = world.Positions.Find(warp.ShipId)!;
        var current = new SpacePosition(saved.X, saved.Y, saved.Z);
        if (warp.Departing)
        {
            warp.StartedAt = DepartureTime(world, warp);
            if (Now <= warp.StartedAt)
            {
                // Before departure the hull can still move on grid. Reconnecting cancels
                // the pending escape without undoing a later position change.
                world.Remove(warp);
                return new(current, null);
            }
        }
        var course = ReadCourse(warp);
        if (warp.Departing)
        {
            current = course.Sample(Now).Position;
            using CatalogDbContext catalog = new(database.CatalogPath);
            SqliteWorld.SetPosition(world, catalog, warp.ShipId, current, warp.SystemId, Now);
            warp.Departing = false;
        }
        if (current.DistanceTo(course.Origin) < NavigationDefinitions.MinimumWarpDistance)
        {
            world.Remove(warp);
            return new(current, null);
        }
        return new(current, course.Origin);
    }

    public void CompleteEmergencyReturn(long pilotId, long shipId)
    {
        using WorldActionScope action = new(database, new(pilots: [pilotId], ships: [shipId]));
        if (action.World.Set<SavedEmergencyWarp>().Find(pilotId) is { Departing: false } warp && warp.ShipId == shipId)
        {
            action.World.Remove(warp);
            action.Commit();
        }
    }

    public void Advance()
    {
        long now = Now;
        var departures = WorldActionScope.Inspect(
            database,
            world =>
                world
                    .Filter<SavedEmergencyWarp>(warp => warp.Departing == true)
                    .Where(warp => warp.StartedAt <= now)
                    .Select(warp => new
                    {
                        warp.PilotId,
                        warp.ShipId,
                        warp.SystemId,
                    })
                    .ToArray()
        );
        if (departures.Length == 0)
        {
            return;
        }
        using CatalogDbContext catalog = new(database.CatalogPath);
        foreach (var departure in departures)
        {
            using WorldActionScope action = new(
                database,
                new(pilots: [departure.PilotId], ships: [departure.ShipId], systems: [departure.SystemId])
            );
            var world = action.World;
            if (world.Set<SavedEmergencyWarp>().Find(departure.PilotId) is not { Departing: true } warp || warp.ShipId != departure.ShipId)
            {
                continue;
            }
            if (!CanResume(world, warp))
            {
                world.Remove(warp);
            }
            else
            {
                warp.StartedAt = DepartureTime(world, warp);
                if (now < warp.StartedAt)
                {
                    action.Commit();
                    continue;
                }
                var sample = ReadCourse(warp).Sample(now);
                SqliteWorld.SetPosition(world, catalog, warp.ShipId, sample.Position, warp.SystemId, now);
                warp.Departing = !sample.Exited;
            }
            action.Commit();
        }
    }
}
