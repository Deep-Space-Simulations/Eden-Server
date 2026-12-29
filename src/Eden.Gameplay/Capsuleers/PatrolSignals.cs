using System.Collections.Concurrent;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;

namespace Eden.Gameplay.Capsuleers;

// Writers only invalidate a patrol's view. They never run AI or acquire a world owner.
public sealed class PatrolSignals
{
    private readonly ConcurrentDictionary<int, List<Watch>> _systems = new();

    public sealed class Watch : IDisposable
    {
        private readonly List<Watch> _peers;
        private const int ContactChanged = 1;
        private const int Motion = 2;
        private int _changed = ContactChanged;

        internal Watch(List<Watch> peers, long ship, SpacePosition anchor)
        {
            _peers = peers;
            Ship = ship;
            Anchor = anchor;
        }

        public long Ship { get; }
        public SpacePosition Anchor { get; }
        public long ProtectionEnds { get; private set; } = long.MaxValue;
        public bool SampleLimited { get; private set; }

        public void BeginSample()
        {
            ProtectionEnds = long.MaxValue;
            SampleLimited = false;
        }

        public void LimitSample() => SampleLimited = true;

        public void ProtectionUntil(long until) => ProtectionEnds = Math.Min(ProtectionEnds, until);

        internal void Signal(bool motionOnly) => Interlocked.Or(ref _changed, motionOnly ? Motion : ContactChanged);

        public bool Consume(long now, bool includeMotion = true)
        {
            int pending = Interlocked.Exchange(ref _changed, 0);
            bool changed = (includeMotion ? pending != 0 : (pending & ContactChanged) != 0) || now >= ProtectionEnds;
            if (changed)
            {
                ProtectionEnds = long.MaxValue;
            }
            return changed;
        }

        public void Dispose()
        {
            lock (_peers)
            {
                _peers.Remove(this);
            }
        }
    }

    public Watch Subscribe(int system, long ship, SpacePosition anchor)
    {
        var peers = _systems.GetOrAdd(system, static _ => []);
        var watch = new Watch(peers, ship, anchor);
        lock (peers)
        {
            peers.Add(watch);
        }
        return watch;
    }

    public void Changed(int system, long ship, SpacePosition? position, SpacePosition? previous = null, bool motionOnly = false)
    {
        if (!_systems.TryGetValue(system, out var peers))
        {
            return;
        }
        lock (peers)
        {
            foreach (var watch in peers)
            {
                if (
                    ship != watch.Ship
                    && (position is null || Nearby(watch.Anchor, position) || previous is not null && Nearby(watch.Anchor, previous))
                )
                {
                    watch.Signal(motionOnly);
                }
            }
        }
    }

    private static bool Nearby(SpacePosition anchor, SpacePosition position) =>
        anchor.DistanceTo(position) <= NpcEncounterDefinitions.VisibilityRange;
}
