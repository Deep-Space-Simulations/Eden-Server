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
    private const long DepartureWarpDuration = 5 * TimeSpan.TicksPerSecond;

    private const int FormulaLobbyWave = 0;
    private const int ImperialPaladin = 24904;
    private const long FormulaEscapeDelay = 6 * TimeSpan.TicksPerSecond;

    private static void ScheduleRescueDeparture(WorldAction world, SavedMission mission, long now) =>
        ScheduleDeparture(world, mission, mission.Wave, checked(now + RescueDelay));

    // An initial wave has no pending spawn timer. Its slot can track a scripted departure across checkpoints.
    private static void ScheduleDeparture(WorldAction world, SavedMission mission, int wave, long dueAt)
    {
        world.Add(
            new SavedMissionReinforcement
            {
                MissionId = mission.Id,
                Wave = wave,
                SystemId = mission.SystemId,
                DueAt = dueAt,
            }
        );
    }

    private static void AdvanceDeparture(WorldAction world, SavedMission mission, SavedMissionReinforcement timer, long now, int typeId)
    {
        var npc = world
            .Filter<WorldNpc>(n =>
                n.EncounterId == MissionRules.FirstSiteId + mission.Id
                && n.AnchorKind == NpcAnchorKind.Mission
                && n.TypeId == typeId
                && n.RetiredAt == null
                && n.DestroyedAt == null
            )
            .AsEnumerable()
            .SingleOrDefault(n => world.Set<SavedMissionMember>().Find(n.Id)?.Wave == timer.Wave);
        if (npc is null)
        {
            world.Remove(timer);
            return;
        }
        if (npc.Navigation == NpcNavigationState.Warping || now >= timer.DueAt + DepartureWarpDuration)
        {
            npc.RetiredAt = now;
            world.Remove(timer);
            return;
        }
        // Keep the warp origin fixed across movement ticks and checkpoints.
        (npc.HomeX, npc.HomeY, npc.HomeZ) = (npc.X, npc.Y, npc.Z);
        npc.Navigation = NpcNavigationState.Warping;
        npc.MotionAt = timer.DueAt;
        timer.DueAt = checked(timer.DueAt + DepartureWarpDuration);
        npc.ExpiresAt = timer.DueAt;
    }

    internal static NpcWarpTransit? DepartureTransit(WorldNpc npc)
    {
        if (
            npc.AnchorKind != NpcAnchorKind.Mission
            || npc.TypeId is not (MissionTrackingRules.DamagedVesselType or ImperialPaladin)
            || npc.Navigation != NpcNavigationState.Warping
            || npc.ExpiresAt is not long end
        )
        {
            return null;
        }
        SpacePosition origin = new(npc.HomeX!.Value, npc.HomeY!.Value, npc.HomeZ!.Value);
        var destination = origin + new SpacePosition(WarpCapacitorRules.AstronomicalUnit, 0, 0);
        return new(origin, destination, end - DepartureWarpDuration, end, 5);
    }
}
