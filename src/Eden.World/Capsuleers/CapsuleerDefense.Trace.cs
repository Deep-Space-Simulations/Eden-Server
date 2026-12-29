using System.Collections.Concurrent;
using System.Globalization;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Inventory;
using Eden.Infrastructure.Diagnostics;
using Eden.World.Runtime.Combat;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerDefense
{
    // One baseline per traced pilot. Passive recharge alone never emits a line.
    private readonly ConcurrentDictionary<long, CombatSample> _lastReported = new();

    internal sealed record CombatSample(
        long Ship,
        long Target,
        bool Locked,
        string Move,
        DogmaEffect? Drive,
        bool MwdBlocked,
        bool WarpBlocked,
        bool Retreat,
        bool Exhausted,
        double Speed,
        double Maximum,
        double Distance,
        HullDamage Fractions
    )
    {
        internal bool Changed(CombatSample previous) =>
            Ship != previous.Ship
            || Target != previous.Target
            || Locked != previous.Locked
            || Move != previous.Move
            || Drive != previous.Drive
            || MwdBlocked != previous.MwdBlocked
            || WarpBlocked != previous.WarpBlocked
            || Retreat != previous.Retreat
            || Exhausted != previous.Exhausted
            || Maximum != previous.Maximum
            || Math.Abs(Speed - previous.Speed) >= 100
            || (Speed < 1) != (previous.Speed < 1)
            || Math.Abs(Distance - previous.Distance) >= 2_000
            || Fell(previous.Fractions.Shield, Fractions.Shield)
            || Fell(previous.Fractions.Armor, Fractions.Armor)
            || Fell(previous.Fractions.Structure, Fractions.Structure);

        private static bool Fell(double before, double after) => before >= after + .05 || before > 0 && after == 0;
    }

    private bool ReportChange(long pilot, CombatSample sample)
    {
        if (_lastReported.TryGetValue(pilot, out var previous) && !sample.Changed(previous))
        {
            return false;
        }
        _lastReported[pilot] = sample;
        return true;
    }

    internal static string Vitals(LiveCombatShip? live, ShipHealth status, long now, double? before = null)
    {
        double? cap = live is null ? null : AvailableCapacitor(live, now);
        double? percent = live is { CapacitorCapacity: > 0 } ? 100 * cap / live.CapacitorCapacity : null;
        var hp = status.Remaining;
        var max = status.Defense;
        var fraction = hp.Fractions(max);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"capBefore={before:F1} cap={cap:F1} capMax={live?.CapacitorCapacity:F1} capPct={percent:F1} "
                + $"shield={hp.Shield:F1}/{max.Shield:F1} shieldPct={100 * fraction.Shield:F1} "
                + $"armor={hp.Armor:F1}/{max.Armor:F1} armorPct={100 * fraction.Armor:F1} "
                + $"hull={hp.Structure:F1}/{max.Structure:F1} hullPct={100 * fraction.Structure:F1}"
        );
    }

    // Auxiliary actions run outside the ordinary activation pass. Only read their
    // resident snapshot when the operator explicitly selected this pilot.
    private void TraceAction(
        long pilot,
        long ship,
        long now,
        string action,
        long module,
        int type,
        DogmaEffect effect,
        long target,
        string? reason = null
    )
    {
        if (!BotCombatTrace.Enabled(pilot))
        {
            return;
        }
        LiveCombatShip? live;
        try
        {
            live = LiveCombatRuntime.Find(database.Path, pilot)?.DefenseShip(pilot, now);
        }
        catch (InvalidDataException)
        {
            // A departing ship may already have left the system when its modules stop.
            live = null;
        }
        string vitals =
            live is not null && live.ShipId == ship ? Vitals(live, new(ship, live.Health.Defense, live.Health.At(now)), now) : "";
        BotCombatTrace.Write(
            pilot,
            $"ship={ship} time={now} event={action} module={module} type={type} effect={effect} target={target} {vitals}"
                + (reason is null ? "" : $" reason={reason}")
        );
    }
}
