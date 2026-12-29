using Eden.Gameplay.Flight;

namespace Eden.Gameplay.Agents;

public sealed record MissionTrackingTarget(int TypeId, long ItemId, SpacePosition Position);

public sealed record MissionTrackingGate(long ItemId, SpacePosition RoomPosition);

public sealed record MissionTrackingEntry(MissionOffer Offer, IReadOnlyList<SpacePosition> Rooms)
{
    public IReadOnlyList<MissionTrackingTarget> Targets { get; init; } = [];
    public MissionTrackingTarget? ApproachTarget { get; init; }
    public IReadOnlyList<MissionTrackingGate> VisitRoomGates { get; init; } = [];
}

public enum MissionObjectiveKind
{
    Travel,
    TransportMissing,
    TransportPresent,
    DestroyAll,
    Destroy,
    Fetch,
    Mine,
    ReturnCargo,
    Complete,
    TalkToAgent,
    GoToGate,
    Approach,
    ActivateDisruptor,
    ActivateArmorRepairer,
}

public sealed record MissionTrackerObjective(
    MissionObjectiveKind Kind,
    long AgentId,
    int LocationId = 0,
    int TypeId = 0,
    int Quantity = 0,
    long TargetId = 0,
    int? ObjectNameId = null
);

public sealed record MissionTrackingState(
    MissionTrackerObjective Current,
    IReadOnlyList<MissionTrackerObjective> Objectives,
    bool InDungeon
);

public static class MissionTrackingRules
{
    // Build 3662168, Avenge a Fallen Comrade, Blood Raiders variant, object 583523.
    public const int BloodHabitat = 1183;
    public const int HabitatRoom = 13856;
    public const int HabitatName = 149223;
    public const int ThreatFromAfarAmarr = 2232;
    public const int SoftDrinkWarsAmarr = 4659;
    public const int AngelOfMercyAmarr = 15107;

    // Build 3662168, Amarr Soldier of Fortune part 3, client objective chain 33.
    public const int UndividedAttentionAmarr = 15111;
    public const int FleeingPirateType = 2010;
    public const int WarpDisruptorGroup = 52;
    public const int FriendInNeedAmarr = 15116;
    public const int DamagedVesselType = 32471;
    public const int RemoteArmorGroup = 325;

    public static bool IsModuleLesson(int missionId) => missionId is UndividedAttentionAmarr or FriendInNeedAmarr;

    // The Swap (Soldier of Fortune, part 1) uses objective chain 33 in all four empires.
    public static bool TracksEntranceGate(int missionId) =>
        missionId is BloodHabitat or SoftDrinkWarsAmarr or 15102 or 15103 or 15104 or 15105;

    // Build 3662168, Enforcer part 10, mission graph 344 and objective chain 32.
    public static bool IsCashFlowFinale(int missionId) => missionId is 3149 or 3150 or 3151 or 3152;

    public static MissionTrackingState Read(MissionTrackingEntry entry, int systemId, long? stationId, SpacePosition? position)
    {
        var offer = entry.Offer;
        if (offer.State != MissionState.Accepted)
        {
            throw new InvalidDataException("Track accepted missions only.");
        }
        bool inDungeon =
            offer.Kind is MissionKind.Combat or MissionKind.Mining
            && systemId == offer.SystemId
            && position is { } point
            && entry.Rooms.Any(room => room.DistanceTo(point) <= MissionRules.ArrivalRange);
        var complete = new MissionTrackerObjective(MissionObjectiveKind.Complete, offer.Agent.Id);
        if (offer.Kind == MissionKind.AgentHandoff && offer.EpicArcTargetAgentId is not null)
        {
            // The tracker builds its objective rows without the mission's bookmark list, so a
            // TalkToAgent row cannot be constructed there at all. Report the hand-off as travel
            // to the contact instead; its dungeon bookmark drives the warp/dock button.
            var contact = new MissionTrackerObjective(
                MissionObjectiveKind.Travel,
                offer.Agent.Id,
                offer.EpicArcTargetStation ?? offer.EpicArcTargetSystem ?? 0
            );
            return new(contact, [contact, complete], false);
        }
        if (offer.Kind == MissionKind.Choice)
        {
            return new(complete, [complete], false);
        }
        if (offer.Cargo is { } cargo)
        {
            var space = cargo.DestinationStation == offer.Agent.Id ? offer.Agent.Space : null;
            var missing = new MissionTrackerObjective(
                MissionObjectiveKind.TransportMissing,
                offer.Agent.Id,
                space?.SystemId ?? cargo.DestinationStation,
                cargo.TypeId,
                cargo.Quantity
            );
            // The pickup line carries no location of its own, so a pickup in another system
            // left the tracker with a row the pilot could not act on. Guide the flight first;
            // the pickup entry takes over once the pilot arrives.
            var pickup =
                cargo.PickupSystemId != systemId
                    ? new MissionTrackerObjective(MissionObjectiveKind.Travel, offer.Agent.Id, cargo.PickupSystemId)
                    : null;
            var present = missing with { Kind = MissionObjectiveKind.TransportPresent };
            bool atDestination = space is null
                ? position is null && stationId == cargo.DestinationStation
                : FixedAgentRules.InRange(space, systemId, position);
            var current =
                !offer.ObjectiveComplete ? pickup ?? missing
                : atDestination ? complete
                : present;
            return new(current, pickup is null ? [missing, present, complete] : [pickup, missing, present, complete], false);
        }
        var travel = new MissionTrackerObjective(MissionObjectiveKind.Travel, offer.Agent.Id, offer.SystemId);
        if ((offer.Kind == MissionKind.Trade || offer.RequiresScanner) && offer.Retrieval is { } trade)
        {
            var fetchTrade = new MissionTrackerObjective(
                MissionObjectiveKind.Fetch,
                offer.Agent.Id,
                TypeId: trade.TypeId,
                Quantity: trade.Quantity
            );
            var returnTrade = fetchTrade with
            {
                Kind = MissionObjectiveKind.TransportPresent,
                LocationId = offer.Agent.MissionLocationId!.Value,
            };
            bool atAgent = offer.Agent.Space is { } space
                ? FixedAgentRules.InRange(space, systemId, position)
                : stationId == offer.Agent.StationId && position is null;
            return new(
                !offer.ObjectiveComplete ? fetchTrade
                    : atAgent ? complete
                    : returnTrade,
                [fetchTrade, returnTrade, complete],
                inDungeon
            );
        }
        if (offer.Kind == MissionKind.Mining && offer.Retrieval is { } ore)
        {
            var mine = new MissionTrackerObjective(MissionObjectiveKind.Mine, offer.Agent.Id, TypeId: ore.TypeId, Quantity: ore.Quantity);
            var returnToAgent = mine with { Kind = MissionObjectiveKind.ReturnCargo, LocationId = offer.Agent.StationId!.Value };
            var clearEnemies = new MissionTrackerObjective(MissionObjectiveKind.DestroyAll, offer.Agent.Id);
            return new(
                offer.ObjectiveComplete ? (stationId == offer.Agent.StationId ? complete : returnToAgent)
                    : !inDungeon ? travel
                    : offer.MiningCombatRequired && ore.HasCargo && !offer.CombatComplete ? clearEnemies
                    : mine,
                offer.MiningCombatRequired
                    ? [travel, mine, clearEnemies, returnToAgent, complete]
                    : [travel, mine, returnToAgent, complete],
                inDungeon
            );
        }
        if (TracksEntranceGate(offer.MissionId) && !offer.ObjectiveComplete && inDungeon && position is { } pointInRoom)
        {
            var entrance = entry.VisitRoomGates.FirstOrDefault(g => g.RoomPosition.DistanceTo(pointInRoom) <= MissionRules.ArrivalRange);
            if (entrance is not null)
            {
                var activateGate = new MissionTrackerObjective(MissionObjectiveKind.GoToGate, offer.Agent.Id, TargetId: entrance.ItemId);
                return new(activateGate, [activateGate, complete], true);
            }
        }
        if (IsCashFlowFinale(offer.MissionId))
        {
            // GoToGate runs the guardian guide before the gate guide. DestroyAll starts conversation
            // 3112 and lets the client follow the tower and then the capsule by type on the final grid.
            var gate = position is { } location
                ? entry.VisitRoomGates.FirstOrDefault(g => g.RoomPosition.DistanceTo(location) <= MissionRules.ArrivalRange)
                : null;
            var step = gate is null
                ? new MissionTrackerObjective(MissionObjectiveKind.DestroyAll, offer.Agent.Id)
                : new MissionTrackerObjective(MissionObjectiveKind.GoToGate, offer.Agent.Id, TargetId: gate.ItemId);
            if (offer.ObjectiveComplete)
            {
                return new(complete, [complete], inDungeon);
            }
            return inDungeon ? new(step, [step, complete], true) : new(travel, [travel, complete], false);
        }
        if (offer.VisitObjective)
        {
            if (
                !offer.ObjectiveComplete
                && inDungeon
                && position is { } atRoom
                && entry.VisitRoomGates.FirstOrDefault(gate => gate.RoomPosition.DistanceTo(atRoom) <= MissionRules.ArrivalRange)
                    is { } gate
            )
            {
                var nextGate = new MissionTrackerObjective(MissionObjectiveKind.GoToGate, offer.Agent.Id, TargetId: gate.ItemId);
                return new(nextGate, [travel, nextGate, complete], inDungeon);
            }
            if (entry.ApproachTarget is { } body)
            {
                var approach = new MissionTrackerObjective(
                    MissionObjectiveKind.Approach,
                    offer.Agent.Id,
                    TypeId: body.TypeId,
                    TargetId: body.ItemId
                );
                return new(
                    offer.ObjectiveComplete ? complete
                        : inDungeon ? approach
                        : travel,
                    [travel, approach, complete],
                    inDungeon
                );
            }
            // Build 3662168 uses the dungeon bookmark for TravelTo and the agent's return bookmark for AllObjectivesComplete.
            return new(offer.ObjectiveComplete ? complete : travel, [travel, complete], inDungeon);
        }
        if (offer.ContainerObjective && offer.Retrieval is { } containerPickup)
        {
            // The stage completes by emptying a mission container, not by clearing its
            // (optional) escorts. Without this the tracker asked for a clearance that can
            // never be met and never mentioned the cargo the agent actually wants.
            var fetchPickup = new MissionTrackerObjective(
                MissionObjectiveKind.Fetch,
                offer.Agent.Id,
                TypeId: containerPickup.TypeId,
                Quantity: containerPickup.Quantity
            );
            var returnPickup = fetchPickup with
            {
                Kind = MissionObjectiveKind.TransportPresent,
                LocationId = offer.Agent.MissionLocationId ?? offer.Agent.StationId ?? offer.SystemId,
            };
            bool atPickupAgent = offer.Agent.Space is { } pickupAgent
                ? FixedAgentRules.InRange(pickupAgent, systemId, position)
                : position is null && stationId == offer.Agent.StationId;
            return new(
                !offer.ObjectiveComplete ? fetchPickup
                    : atPickupAgent ? complete
                    : returnPickup,
                [fetchPickup, returnPickup, complete],
                inDungeon
            );
        }
        if (IsModuleLesson(offer.MissionId))
        {
            bool repair = offer.MissionId == FriendInNeedAmarr;
            int type = repair ? DamagedVesselType : FleeingPirateType;
            var vessel = entry.Targets.FirstOrDefault(n => n.TypeId == type);
            var activate = new MissionTrackerObjective(
                repair ? MissionObjectiveKind.ActivateArmorRepairer : MissionObjectiveKind.ActivateDisruptor,
                offer.Agent.Id,
                TypeId: type,
                TargetId: vessel?.ItemId ?? 0
            );
            if (offer.ObjectiveComplete)
            {
                return new(complete, [complete], inDungeon);
            }
            return inDungeon ? new(activate, [activate, complete], true) : new(travel, [travel, activate, complete], false);
        }
        if (offer.MissionId == ThreatFromAfarAmarr && offer.ObjectiveComplete)
        {
            return new(complete, [complete], inDungeon);
        }
        var destroy = new MissionTrackerObjective(MissionObjectiveKind.DestroyAll, offer.Agent.Id);
        var target = position is { } at
            ? entry.Targets.FirstOrDefault(target => target.Position.DistanceTo(at) <= MissionRules.ArrivalRange)
            : null;
        MissionTrackerObjective DestroyTarget(MissionTrackingTarget body) =>
            new(
                MissionObjectiveKind.Destroy,
                offer.Agent.Id,
                TypeId: body.TypeId,
                TargetId: body.ItemId,
                ObjectNameId: offer.MissionId == BloodHabitat ? HabitatName : null
            );
        var combat = target is null ? destroy : DestroyTarget(target);
        var fetch = offer.Retrieval is { } retrieval
            ? new MissionTrackerObjective(
                MissionObjectiveKind.Fetch,
                offer.Agent.Id,
                TypeId: retrieval.TypeId,
                Quantity: retrieval.Quantity
            )
            : null;
        var returnLoot =
            fetch is not null && offer.Agent.MissionLocationId is int destinationLocation
                ? fetch with
                {
                    Kind = MissionObjectiveKind.ReturnCargo,
                    LocationId = destinationLocation,
                }
                : null;
        bool atIssuer = offer.Agent.Space is { } issuer
            ? FixedAgentRules.InRange(issuer, systemId, position)
            : position is null && stationId == offer.Agent.StationId;
        if (offer.MissionId == SoftDrinkWarsAmarr && fetch is not null && returnLoot is not null)
        {
            var step =
                offer.ObjectiveComplete ? (atIssuer ? complete : returnLoot)
                : inDungeon || offer.CombatComplete ? fetch
                : travel;
            return new(step, [travel, fetch, returnLoot, complete], inDungeon);
        }
        MissionTrackerObjective active = offer.ObjectiveComplete
            ? returnLoot is not null && !atIssuer
                ? returnLoot
                : complete
            : offer.CombatComplete && fetch is not null
                ? fetch
                : !inDungeon
                    ? travel
                    : combat;
        var goals = entry.Targets.Select(DestroyTarget).ToArray();
        List<MissionTrackerObjective> objectives = inDungeon ? [] : [travel];
        // A blanket DestroyAll and one Destroy per target both render with the same bookmark
        // header, so ship whichever is more specific instead of both.
        if (goals.Length == 0)
        {
            objectives.Add(destroy);
        }
        else
        {
            objectives.AddRange(goals);
        }
        if (fetch is not null)
        {
            objectives.Add(fetch);
        }
        if (returnLoot is not null)
        {
            objectives.Add(returnLoot);
        }
        objectives.Add(complete);
        return new(active, objectives.AsReadOnly(), inDungeon);
    }
}
