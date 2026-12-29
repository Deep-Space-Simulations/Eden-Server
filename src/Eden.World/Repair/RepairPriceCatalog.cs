using Eden.Data.Catalog;
using Eden.Gameplay.Thermal;
using Eden.World.Catalog;

namespace Eden.World.Repair;

internal static class RepairPriceCatalog
{
    private static readonly CatalogDefinition<long> s_prices = new("station-repair-base-price", ReadPrice);

    internal static long Price(CatalogDbContext catalog, int type) => catalog.Definition(s_prices, type);

    private static long ReadPrice(CatalogDbContext catalog, int type)
    {
        var source = catalog.Read(CatalogData.Client.Types, (long)type);
        return ComputedBasePrice(catalog, type, source?.BasePrice ?? 0, source?.PortionSize ?? 1);
    }

    // Both facilities and nanite paste use the static inventoryUtil.GetComputedBasePrice(typeID, 1) valuation.
    internal static long ComputedBasePrice(CatalogDbContext catalog, int type, double basePrice, long portionSize)
    {
        var rows = catalog.Read(CatalogData.Client.Typematerials, (long)type)?.Materials ?? [];
        var materials = rows.Select(row =>
            {
                var material = row.MaterialTypeID is long id ? catalog.Read(CatalogData.Client.Types, id) : null;
                if (
                    material?.BasePrice is not double price
                    || material.PortionSize is not long portion
                    || row.Quantity is not long quantity
                )
                {
                    throw new InvalidDataException("Missing repair material price.");
                }
                return new NaniteMaterialValue(price, portion, quantity);
            })
            .ToArray();
        return NaniteRepairRules.ComputedBasePrice(basePrice, portionSize, materials);
    }
}
