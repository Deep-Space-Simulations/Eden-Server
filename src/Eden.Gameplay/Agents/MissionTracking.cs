using Eden.Gameplay.Flight;

namespace Eden.Gameplay.Agents;

public sealed record MissionTrackingTarget(int TypeId, long ItemId, SpacePosition Position);

public sealed record MissionTrackingGate(int RoomIndex, long GateId, int DestinationRoom);

public sealed record MissionTrackingEntry(MissionOffer Offer, IReadOnlyList<SpacePosition> Rooms)
{
    public IReadOnlyList<MissionTrackingTarget> Targets { get; init; } = [];

    public IReadOnlyList<MissionTrackingGate> Gates { get; init; } = [];

    public int LiveEnemies { get; init; }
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
    DropInContainer,
    Approach,
    GoToGate,
}

public sealed record MissionTrackerObjective(
    MissionObjectiveKind Kind,
    long AgentId,
    int LocationId = 0,
    int TypeId = 0,
    int Quantity = 0,
    long TargetId = 0,
    int ContainerType = 0
);

public sealed record MissionTrackingState(
    MissionTrackerObjective Current,
    IReadOnlyList<MissionTrackerObjective> Objectives,
    bool InDungeon
);

public static class MissionTrackingRules
{
    private static int IndexOfRoom(IReadOnlyList<SpacePosition> rooms, SpacePosition position)
    {
        for (int index = 0; index < rooms.Count; index++)
        {
            if (rooms[index].DistanceTo(position) <= MissionRules.ArrivalRange)
            {
                return index;
            }
        }
        return -1;
    }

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
        if (offer.Kind == MissionKind.AgentHandoff && offer.EpicArcTargetAgentId is long destination)
        {
            // AllObjectivesComplete with the contact as its agent id: the client's
            // TalkToAgentObjective dereferences a bookmark in __init__ that this client never
            // hands to the tracker (CreateObjective is called without bookmarks, the row vanishes),
            // while AllObjectivesComplete renders and, once docked at the contact's station,
            // offers the conversation button, which opens the dialogue of its agent id.
            var handoff = new MissionTrackerObjective(MissionObjectiveKind.Complete, destination);
            return new(handoff, [handoff], false);
        }
        if (offer.Kind == MissionKind.Choice)
        {
            return new(complete, [complete], false);
        }
        if (offer.Deposit is not null && offer.ObjectiveComplete)
        {
            return new(complete, [complete], inDungeon);
        }
        if (offer.Deposit is { } depositCargo && !offer.ObjectiveComplete)
        {
            // The agent hands the cargo over in the station hangar, so the first step is loading it
            // into the ship; once it is aboard the stage is a drop into the mission container, not a
            // clearance - the escorts are optional and killing them all never moves the tracker on.
            var load = new MissionTrackerObjective(
                MissionObjectiveKind.Fetch,
                offer.Agent.Id,
                TypeId: depositCargo.TypeId,
                Quantity: depositCargo.Quantity
            );
            var drop = new MissionTrackerObjective(
                MissionObjectiveKind.DropInContainer,
                offer.Agent.Id,
                TypeId: depositCargo.TypeId,
                Quantity: depositCargo.Quantity,
                TargetId: depositCargo.ContainerId,
                ContainerType: depositCargo.ContainerType
            );
            var fly = new MissionTrackerObjective(MissionObjectiveKind.Travel, offer.Agent.Id, offer.SystemId);
            var current =
                !depositCargo.HasCargo ? load
                : inDungeon ? drop
                : fly;
            return new(current, [load, drop, complete], inDungeon);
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
        if (offer.VisitObjective)
        {
            // Fly to the stage's approach point. Without this the tracker fell through to
            // DestroyAll and told the pilot to clear optional escorts that never end the stage.
            // Only an acceleration gate reads as "activate the gate"; other visit targets (a
            // starbase structure, a wreck) use the generic approach objective, which names the
            // object instead of a gate that is not there.
            var visit = offer.CareerVisit switch
            {
                { ObjectId: > 0, GroupId: MissionGateRules.AccelerationGateGroup } gate => new MissionTrackerObjective(
                    MissionObjectiveKind.GoToGate,
                    offer.Agent.Id,
                    TargetId: gate.ObjectId
                ),
                { ObjectId: > 0 } marker => new MissionTrackerObjective(
                    MissionObjectiveKind.Approach,
                    offer.Agent.Id,
                    TypeId: marker.TypeId,
                    TargetId: marker.ObjectId
                ),
                _ => new MissionTrackerObjective(MissionObjectiveKind.Travel, offer.Agent.Id, offer.SystemId),
            };
            if (!offer.ObjectiveComplete)
            {
                return new(visit, [visit, complete], inDungeon);
            }
            // Once the visit is done the completed mission's own row carries the hand-in: the
            // journal ships the agent-base bookmark, which gives it the set-destination / dock
            // button while away and the conversation button once docked; a Travel row looks for a
            // "dungeon" bookmark and ends up with no button at all.
            return new(complete, [visit, complete], inDungeon);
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
        var destroy = new MissionTrackerObjective(MissionObjectiveKind.DestroyAll, offer.Agent.Id);
        var target = position is { } at
            ? entry.Targets.FirstOrDefault(target => target.Position.DistanceTo(at) <= MissionRules.ArrivalRange)
            : null;
        var combat = target is null
            ? destroy
            : new MissionTrackerObjective(MissionObjectiveKind.Destroy, offer.Agent.Id, TypeId: target.TypeId, TargetId: target.ItemId);
        if (inDungeon && entry.LiveEnemies == 0 && position is { } here)
        {
            // The room is cleared but the mission continues in the next one: point at the gate that
            // leads on instead of demanding a clearance that is already done.
            int room = IndexOfRoom(entry.Rooms, here);
            if (entry.Gates.FirstOrDefault(gate => gate.RoomIndex == room && gate.DestinationRoom != room) is { } next)
            {
                combat = new MissionTrackerObjective(MissionObjectiveKind.GoToGate, offer.Agent.Id, TargetId: next.GateId);
            }
        }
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
        MissionTrackerObjective active = offer.ObjectiveComplete
            ? returnLoot is not null && !atIssuer
                ? returnLoot
                : complete
            : offer.CombatComplete && fetch is not null
                ? fetch
                : !inDungeon
                    ? travel
                    : combat;
        var goals = entry
            .Targets.Select(target => new MissionTrackerObjective(
                MissionObjectiveKind.Destroy,
                offer.Agent.Id,
                TypeId: target.TypeId,
                TargetId: target.ItemId
            ))
            .ToArray();
        List<MissionTrackerObjective> objectives = inDungeon ? [] : [travel];
        // A blanket DestroyAll and one Destroy per target both render with the same bookmark
        // header, so ship whichever is more specific instead of both.
        if (goals.Length == 0)
        {
            objectives.Add(combat);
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
