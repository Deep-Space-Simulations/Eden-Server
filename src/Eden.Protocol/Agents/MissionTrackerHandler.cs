using System.Collections.Concurrent;
using Eden.Gameplay.Agents;
using Eden.Infrastructure.Registration;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;

namespace Eden.Protocol.Agents;

[Injectable(InjectionType.Scoped)]
internal sealed class MissionTrackerHandler(INpcDirectory directory, IPilotMissions missions, MissionExpirySignal expirations)
    : ISelectedPilotCallHandler,
        IDisposable
{
    private long? _pilot;
    private readonly Dictionary<long, MissionTrackerObjective> _known = [];
    private readonly HashSet<long> _departingTours = [];
    private readonly ConcurrentQueue<MissionExpired> _expired = new();
    public bool IsMonitoring => _known.Count > 0 || !_expired.IsEmpty;

    internal void Enter(PilotCallContext context)
    {
        long? pilot = context.Selected ? context.Pilot.PilotId : null;
        if (_pilot == pilot)
        {
            return;
        }
        Reset();
        if (pilot is long selected)
        {
            _pilot = selected;
            expirations.Subscribe(selected, _expired.Enqueue);
        }
    }

    internal void ResetTracking()
    {
        _known.Clear();
        _departingTours.Clear();
    }

    public void Reset()
    {
        if (_pilot is long pilot)
        {
            expirations.Unsubscribe(pilot, _expired.Enqueue);
            _pilot = null;
        }
        _expired.Clear();
        ResetTracking();
    }

    public void Dispose() => Reset();

    public void Advance(PilotCallContext context)
    {
        if (!context.Selected)
        {
            Reset();
            return;
        }
        Enter(context);
        var entries = missions.Tracking(context.Pilot.PilotId);
        while (_expired.TryDequeue(out var expiry))
        {
            if (expiry.EpicArc)
            {
                context.Notifications.Add(new EpicArcJournalChanged());
            }
            context.Notifications.Add(new AgentMissionChanged(AgentMissionChanged.OfferExpired, expiry.AgentId));
            if (expiry.Research)
            {
                context.Notifications.Add(new ResearchChanged("research_update_ppd"));
            }
        }
        List<MissionTrackerUpdate> updates = [];
        HashSet<long> current = [];
        foreach (var entry in entries)
        {
            long agent = entry.Offer.Agent.Id;
            var objective = TrackedObjective(context, entry);
            current.Add(agent);
            if (
                DepartingTourGate(context, entry, objective) is null
                && (!_known.TryGetValue(agent, out var previous) || previous != objective)
            )
            {
                updates.Add(new(agent, objective));
                _known[agent] = objective;
            }
        }
        foreach (long agent in _known.Keys.Where(agent => !current.Contains(agent)).ToArray())
        {
            updates.Add(new(agent, null));
            _known.Remove(agent);
            _departingTours.Remove(agent);
        }
        if (updates.Count > 0)
        {
            context.Notifications.Add(new MissionsUpdated(updates));
        }
    }

    private static MissionTrackingState State(PilotCallContext context, MissionTrackingEntry entry) =>
        MissionTrackingRules.Read(
            entry,
            context.Pilot.SystemId,
            context.Pilot.Position is null ? context.Pilot.DockedLocationId : null,
            context.Flight.InWarp ? null : context.Pilot.Position
        );

    private static MissionTrackerObjective TrackedObjective(PilotCallContext context, MissionTrackingEntry entry)
    {
        // The Explorer graph subscribes to OnClientEvent_WarpFinished on GoToGate.
        // Arm it during the active warp, using the final course rather than the requested location.
        if (entry.VisitRoomGates.Count != 0 && context.Flight.WarpArrivalPosition is { } destination)
        {
            var arriving = MissionTrackingRules.Read(entry, context.Pilot.SystemId, null, destination).Current;
            if (
                arriving.Kind == MissionObjectiveKind.GoToGate
                || entry.Offer.MissionId == MissionTrackingRules.BloodHabitat && arriving.Kind == MissionObjectiveKind.Destroy
            )
            {
                return arriving;
            }
        }
        var current = State(context, entry).Current;
        // Build 3662168, graphs 313 and 621. MissionFetch selects the configured single_enemy
        // target by type. Destroy tries to write an item ID into the hostile_target list.
        const int runnerDrone = 30366;
        const int secretDocuments = 24734;
        if (
            current is { Kind: MissionObjectiveKind.Destroy, TypeId: runnerDrone }
            && entry.Offer.Retrieval is { TypeId: secretDocuments } cargo
        )
        {
            return new(MissionObjectiveKind.Fetch, current.AgentId, TypeId: cargo.TypeId, Quantity: cargo.Quantity);
        }
        return current;
    }

    private MissionTrackerObjective? DepartingTourGate(
        PilotCallContext context,
        MissionTrackingEntry entry,
        MissionTrackerObjective objective
    )
    {
        long agent = entry.Offer.Agent.Id;
        if (
            objective.Kind != MissionObjectiveKind.Travel
            || entry.VisitRoomGates.Count == 0
            || context.Pilot.Position is null
            || _known.GetValueOrDefault(agent) is not { Kind: MissionObjectiveKind.GoToGate } gate
        )
        {
            _departingTours.Remove(agent);
            return null;
        }
        // Build 3662168's Explorer graph can activate the old gate when its local warp loop ends.
        // Keep the gate until the tracker reads the destination after WarpFinished, or the pilot docks.
        if (context.Flight.InWarp)
        {
            _departingTours.Add(agent);
        }
        return _departingTours.Contains(agent) ? gate : null;
    }

    private MissionTrackerObjective CurrentForClient(PilotCallContext context, MissionTrackingEntry entry)
    {
        var current = TrackedObjective(context, entry);
        if (DepartingTourGate(context, entry, current) is { } gate)
        {
            if (context.Flight.InWarp)
            {
                return gate;
            }
            long agent = entry.Offer.Agent.Id;
            _departingTours.Remove(agent);
            _known[agent] = current;
        }
        return current;
    }

    public PilotCallResult Call(
        PilotCallContext context,
        string service,
        string method,
        object?[] args,
        Dictionary<string, object?>? keywords = null
    )
    {
        if (
            service != "missionTrackerMgr"
            || method is not ("UpdateAllMissions" or "GetMissionInfoItems" or "GetAllMissionObjectives" or "IsInActiveDungeonID")
        )
        {
            return PilotCallResult.Unsupported;
        }
        if (keywords is { Count: > 0 })
        {
            return new PilotCallResult.Failure("Unexpected mission tracker keyword arguments.");
        }
        Enter(context);
        if (method == "UpdateAllMissions")
        {
            object?[] agents;
            if (args is [object?[] agentArray])
            {
                agents = agentArray;
            }
            else if (args is [List<object?> agentList])
            {
                agents = agentList.Cast<object?>().ToArray();
            }
            else
            {
                return new PilotCallResult.Failure("Refresh mission tracking with a list of valid agent IDs.");
            }
            if (agents.Any(id => id is not long agent || directory.Agent(agent) is null))
            {
                return new PilotCallResult.Failure("Refresh mission tracking with a list of valid agent IDs.");
            }
            var entries = missions.Tracking(context.Pilot.PilotId).ToDictionary(entry => entry.Offer.Agent.Id);
            List<MissionTrackerUpdate> updates = [];
            foreach (long agent in agents.Cast<long>().Distinct())
            {
                if (entries.TryGetValue(agent, out var entry))
                {
                    var current = CurrentForClient(context, entry);
                    _known[agent] = current;
                    updates.Add(new(agent, current));
                }
                else
                {
                    _known.Remove(agent);
                    _departingTours.Remove(agent);
                    updates.Add(new(agent, null));
                }
            }
            context.Notifications.Add(new MissionsUpdated(updates));
            return PilotCallResult.None;
        }
        if (args is not [long id] || directory.Agent(id) is null)
        {
            return new PilotCallResult.Failure("Choose a valid mission tracker agent.");
        }
        var selected = missions.Tracking(context.Pilot.PilotId).SingleOrDefault(entry => entry.Offer.Agent.Id == id);
        if (method == "GetMissionInfoItems")
        {
            return selected is null ? PilotCallResult.None : new MissionTrackerObjectiveReply(CurrentForClient(context, selected), true);
        }
        var state = selected is null ? null : State(context, selected);
        return method == "IsInActiveDungeonID"
            ? state?.InDungeon == true
            : new BlueList<MissionTrackerObjectiveReply>(
                state?.Objectives.Select(objective => new MissionTrackerObjectiveReply(objective)).ToArray() ?? []
            );
    }
}
