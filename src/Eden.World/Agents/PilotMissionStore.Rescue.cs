using Eden.Data.World.Agents;
using Eden.Data.World.Combat.Npcs;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Mining;
using Eden.World.Runtime.Economy;

namespace Eden.World.Agents;

internal sealed partial class PilotMissionStore
{
    // Observed gameplay: the first successful cycle unlocked turn-in. The vessel was still repairable for about 12 seconds.
    private const double RescueInitialSpeed = 42;
    private const double RescueApproachDistance = 30_000;

    // Leave the fourth 3 s boundary available to the repair handler on the same tick.
    private const long RescueDelay = 12_500 * TimeSpan.TicksPerMillisecond;
    private const long RescueVisibleWarp = 5 * TimeSpan.TicksPerSecond;

    private static void ScheduleRescueDeparture(WorldAction world, SavedMission mission, long now)
    {
        // This one-wave room has no reinforcements. Reuse its persistent timer and normal mission cleanup.
        world.Add(
            new SavedMissionReinforcement
            {
                MissionId = mission.Id,
                Wave = mission.Wave,
                SystemId = mission.SystemId,
                DueAt = checked(now + RescueDelay),
            }
        );
    }

    private static void AdvanceRescueDeparture(WorldAction world, SavedMission mission, SavedMissionReinforcement timer, long now)
    {
        var npc = world
            .Filter<WorldNpc>(n =>
                n.EncounterId == MissionRules.FirstSiteId + mission.Id
                && n.AnchorKind == NpcAnchorKind.Mission
                && n.TypeId == MissionTrackingRules.DamagedVesselType
                && n.RetiredAt == null
                && n.DestroyedAt == null
            )
            .SingleOrDefault();
        if (npc is null)
        {
            world.Remove(timer);
            return;
        }
        if (npc.Navigation == NpcNavigationState.Warping || now >= timer.DueAt + RescueVisibleWarp)
        {
            npc.RetiredAt = now;
            world.Remove(timer);
            return;
        }
        // Keep the warp origin fixed across movement ticks and checkpoints.
        (npc.HomeX, npc.HomeY, npc.HomeZ) = (npc.X, npc.Y, npc.Z);
        npc.Navigation = NpcNavigationState.Warping;
        npc.MotionAt = timer.DueAt;
        timer.DueAt = checked(timer.DueAt + RescueVisibleWarp);
        npc.ExpiresAt = timer.DueAt;
    }

    internal static NpcWarpTransit? RescueTransit(WorldNpc npc)
    {
        if (
            npc.AnchorKind != NpcAnchorKind.Mission
            || npc.TypeId != MissionTrackingRules.DamagedVesselType
            || npc.Navigation != NpcNavigationState.Warping
            || npc.ExpiresAt is not long end
        )
        {
            return null;
        }
        SpacePosition origin = new(npc.HomeX!.Value, npc.HomeY!.Value, npc.HomeZ!.Value);
        var destination = origin + new SpacePosition(WarpCapacitorRules.AstronomicalUnit, 0, 0);
        return new(origin, destination, end - RescueVisibleWarp, end, 5);
    }
}
