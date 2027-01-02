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
    // A stage change also changes the mission bookmarks, and the client refetches its journal
    // asynchronously after the change event. Re-sending the (unchanged) objective once the fetch
    // has had time to land rebuilds the row with the new bookmarks without a relog.
    private const long SettleMilliseconds = 2500;
    private long? _pilot;
    private readonly Dictionary<long, MissionTrackerObjective> _known = [];
    private readonly Dictionary<long, long> _settle = [];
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

    internal void ResetTracking() => _known.Clear();

    public void Reset()
    {
        if (_pilot is long pilot)
        {
            expirations.Unsubscribe(pilot, _expired.Enqueue);
            _pilot = null;
        }
        _expired.Clear();
        _settle.Clear();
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
        long now = Environment.TickCount64;
        List<MissionTrackerUpdate> updates = [];
        List<long> changed = [];
        HashSet<long> current = [];
        foreach (var entry in entries)
        {
            var objective = State(context, entry).Current;
            current.Add(entry.Offer.Agent.Id);
            if (!_known.TryGetValue(entry.Offer.Agent.Id, out var previous) || previous != objective)
            {
                if (previous is not null)
                {
                    changed.Add(entry.Offer.Agent.Id);
                    _settle[entry.Offer.Agent.Id] = now + SettleMilliseconds;
                }
                updates.Add(new(entry.Offer.Agent.Id, objective));
                _known[entry.Offer.Agent.Id] = objective;
            }
        }
        foreach (long agent in _settle.Keys.Where(agent => !current.Contains(agent)).ToArray())
        {
            _settle.Remove(agent);
        }
        foreach (var entry in entries)
        {
            if (_settle.TryGetValue(entry.Offer.Agent.Id, out long due) && due <= now)
            {
                if (!changed.Contains(entry.Offer.Agent.Id))
                {
                    // The repeated MissionsUpdated is swallowed by the client when the payload is
                    // unchanged, but the journal change event still rebuilds the tracker rows.
                    updates.Add(new(entry.Offer.Agent.Id, _known[entry.Offer.Agent.Id]));
                    changed.Add(entry.Offer.Agent.Id);
                }
                _settle.Remove(entry.Offer.Agent.Id);
            }
        }
        foreach (long agent in _known.Keys.Where(agent => !current.Contains(agent)).ToArray())
        {
            updates.Add(new(agent, null));
            _known.Remove(agent);
        }
        if (updates.Count > 0)
        {
            context.Notifications.Add(new MissionsUpdated(updates));
        }
        // The client caches the mission journal and only refetches it on an agent mission change;
        // without this the bookmarks of a stage transition (site cleared, visit reached) stayed
        // stale until the pilot relogged.
        foreach (long agent in changed)
        {
            context.Notifications.Add(new AgentMissionChanged(AgentMissionChanged.Modified, agent));
        }
    }

    private static MissionTrackingState State(PilotCallContext context, MissionTrackingEntry entry) =>
        MissionTrackingRules.Read(
            entry,
            context.Pilot.SystemId,
            context.Pilot.Position is null ? context.Pilot.DockedLocationId : null,
            context.Flight.InWarp ? null : context.Pilot.Position
        );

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
            foreach (long agent in agents.Cast<long>().Distinct())
            {
                if (entries.TryGetValue(agent, out var entry))
                {
                    _known[agent] = State(context, entry).Current;
                }
                else
                {
                    _known.Remove(agent);
                }
            }
            context.Notifications.Add(
                new MissionsUpdated(
                    agents
                        .Cast<long>()
                        .Distinct()
                        .Select(agent => new MissionTrackerUpdate(
                            agent,
                            entries.TryGetValue(agent, out var entry) ? State(context, entry).Current : null
                        ))
                        .ToArray()
                )
            );
            return PilotCallResult.None;
        }
        if (args is not [long id] || directory.Agent(id) is null)
        {
            return new PilotCallResult.Failure("Choose a valid mission tracker agent.");
        }
        var selected = missions.Tracking(context.Pilot.PilotId).SingleOrDefault(entry => entry.Offer.Agent.Id == id);
        var state = selected is null ? null : State(context, selected);
        return method switch
        {
            "GetAllMissionObjectives" => new BlueList<MissionTrackerObjectiveReply>(
                state?.Objectives.Select(objective => new MissionTrackerObjectiveReply(objective)).ToArray() ?? []
            ),
            "IsInActiveDungeonID" => state?.InDungeon == true,
            _ => state is null ? PilotCallResult.None : new MissionTrackerObjectiveReply(state.Current, true),
        };
    }
}
