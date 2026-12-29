using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Ships;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerHauler
{
    // A view belongs to this visit, not to the saved pilot. Rebuild it on resume, including
    // ships already on grid. Existing combat locks do not require a second reaction delay.
    private PatrolSignals.Watch? _watch;
    private int _watchedSystem;
    private long _sightTicks;
    private long _reactionDue = long.MaxValue;
    private readonly Dictionary<long, long> _noticed = [];
    private SpacePosition? _lastOrigin;
    private long _sampleTicks;
    private long _rotateAt = long.MaxValue;

    internal void StopWatching()
    {
        _watch?.Dispose();
        _watch = null;
        _noticed.Clear();
        _reactionDue = long.MaxValue;
        _lastOrigin = null;
        _rotateAt = long.MaxValue;
    }

    private bool NeedsLook(SpacePosition anchor, long target, long nextLook, bool reporting = false)
    {
        if (defense.Signals is not { } signals)
        {
            return _sightTicks >= nextLook;
        }
        if (_watch is null || _watchedSystem != Pilot.SystemId || _watch.Ship != Pilot.ShipId || _watch.Anchor != anchor)
        {
            StopWatching();
            _watchedSystem = Pilot.SystemId;
            _watch = signals.Subscribe(_watchedSystem, Pilot.ShipId, anchor);
        }
        bool changed = _watch.Consume(Now, includeMotion: target == 0);
        return changed
            || _sightTicks >= _reactionDue
            || _sightTicks >= _rotateAt
            || (target != 0 || reporting && _noticed.Count > 0) && _sightTicks >= nextLook
            || target == 0 && _lastOrigin is not null && Pilot.Position != _lastOrigin;
    }

    private PilotSighting[] PatrolContacts(SpacePosition anchor, double radius, long target)
    {
        // Keep the sample stable while reacting so a crowded grid cannot rotate out every pending target.
        if (_reactionDue == long.MaxValue)
        {
            _sampleTicks = _sightTicks;
        }
        var seen = defense.Observe(Pilot, _sampleTicks, _watch);
        if (_watch is null)
        {
            return seen;
        }
        _lastOrigin = seen.Length > 0 ? Pilot.Position : null;
        _rotateAt =
            _watch.SampleLimited || seen.Length == 12
                ? _sightTicks + TimeSpan.FromSeconds(PilotAwareness.LookSeconds(pilotId)).Ticks
                : long.MaxValue;
        foreach (long ship in _noticed.Keys)
        {
            if (!seen.Any(contact => contact.ShipId == ship))
            {
                _noticed.Remove(ship);
            }
        }
        _reactionDue = long.MaxValue;
        int stage = Work.CareerPlan is { Profession: CapsuleerProfession.Combat } plan ? plan.HighestHullStage : 0;
        long delay = PatrolRules.ReactionTicks(pilotId, stage);
        bool Ready(PilotSighting contact)
        {
            long id = contact.ShipId;
            if (id == target || id == Work.Defense?.TargetId)
            {
                _noticed[id] = 0;
                return true;
            }
            if (
                contact.Hull is HullClass.Capsule or HullClass.Unclassified
                || !PatrolRules.InPursuitRange(Pilot.Position!, anchor, contact.Position, radius)
            )
            {
                _noticed.Remove(id);
                return true;
            }
            if (!_noticed.TryGetValue(id, out long ready))
            {
                _noticed.Add(id, ready = checked(_sightTicks + delay));
            }
            if (_sightTicks >= ready)
            {
                return true;
            }
            _reactionDue = Math.Min(_reactionDue, ready);
            return false;
        }
        return seen.Where(Ready).ToArray();
    }
}
