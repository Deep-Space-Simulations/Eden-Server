namespace Eden.Gameplay.Repair;

public sealed record RepairBudget(long ChargedCents, double Fraction);

public static class RepairRules
{
    // Build 3662168 repair/__init__.pyj and dogma attributes 1276 (damaged) and 1264 (burned out).
    private const double StationMultiplier = 0.1;
    private const int DamagedModuleMultiplier = 5;
    private const int BurnedOutModuleMultiplier = 10;

    public static double StationRate(long basePrice, double maxHealth, double damage, bool module)
    {
        if (basePrice == 0 || maxHealth <= 0)
        {
            // Retain Eden's nominal tariff for unpriced types such as rookie ships.
            return 1;
        }
        int multiplier =
            !module ? 1
            : damage >= maxHealth ? BurnedOutModuleMultiplier
            : DamagedModuleMultiplier;
        // The client bills whole damage points. Cap the bill even if a refit reduced the item's maximum HP.
        double points = Math.Ceiling(damage);
        double rate = basePrice * (StationMultiplier * multiplier) / Math.Max(maxHealth, points);
        return points > 0 ? Math.Max(0.01 / points, rate) : rate;
    }

    public static RepairBudget Allocate(IEnumerable<RepairQuote> quotes, long paymentCents)
    {
        if (paymentCents < 0)
        {
            throw new InvalidDataException("Repair payments cannot be negative.");
        }
        // RepairShopWindow.RepairItems submits the sum before rounding to wallet precision.
        double total = 0;
        bool burnedOut = false;
        foreach (var quote in quotes.Where(q => q.Damage > 0))
        {
            total += Math.Ceiling(quote.Damage) * quote.IskPerDamagePoint;
            burnedOut |= quote.BurnedOut;
        }
        long cost = RepairDefinitions.PaymentCents(total);
        long charged = Math.Min(paymentCents, cost);
        if (burnedOut && charged > 0 && charged < cost)
        {
            // A token payment must not turn a burned-out module into a half-price repair.
            throw new InvalidDataException("A repair including a burned-out module requires full payment.");
        }
        return new(charged, cost == 0 ? 0 : charged / (double)cost);
    }

    public static ShipRepair Apply(long shipId, double armorDamage, double structureDamage, RepairBudget budget) =>
        new(shipId, armorDamage * budget.Fraction, structureDamage * budget.Fraction);
}
