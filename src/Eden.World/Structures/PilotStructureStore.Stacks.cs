using Eden.Data.World.Characters;
using Eden.Data.World.Industry;
using Eden.Data.World.Inventory;
using Eden.Data.World.Structures;
using Eden.Gameplay.Industry;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Structures;
using Eden.World.Catalog;
using Eden.World.Inventory;
using Eden.World.Runtime.Economy;

namespace Eden.World.Structures;

internal sealed partial class PilotStructureStore
{
    public IReadOnlyList<InventoryChange> MergeInventory(
        long pilotId,
        long structureId,
        long sourceLocationId,
        IReadOnlyList<InventoryStackMerge> operations
    ) =>
        Mutate(
            pilotId,
            structureId,
            null,
            (world, catalog, now) =>
            {
                var structure = Require(world, structureId);
                _ = Manage(world, structure, pilotId);
                InventoryStackRules.CheckMergeSelection(operations);
                var ids = operations.SelectMany(operation => new[] { operation.SourceItemId, operation.TargetItemId }).Distinct().ToArray();
                var items = world.Set<OwnedItem>().Where(item => Enumerable.Contains(ids, item.Id)).ToDictionary(item => item.Id);
                if (items.Count != ids.Length)
                {
                    throw new InvalidDataException("Merge corporation-owned stacks in this structure's inventory.");
                }
                long[] sourceOwners = operations.Select(operation => items[operation.SourceItemId].OwnerId).Distinct().ToArray();
                if (sourceOwners.Length != 1)
                {
                    throw new InvalidDataException("Merge stacks from one owner into corporation-owned stacks in this structure.");
                }
                long sourceOwner = sourceOwners[0];
                if (sourceOwner != pilotId && sourceOwner != structure.CorporationId)
                {
                    throw new InvalidDataException("Merge stacks from one owner into corporation-owned stacks in this structure.");
                }
                bool pilotSource = sourceOwner == pilotId;
                var targets = operations.Select(operation => items[operation.TargetItemId]);
                if (
                    targets.Any(item =>
                        item.OwnerId != structure.CorporationId
                        || item.LocationId != structure.Id
                        || item.FlagId == (int)InventoryFlag.AssetSafety
                        || item.FlagId == (int)InventoryFlag.MoonMaterialBay
                    )
                )
                {
                    throw new InvalidDataException("Merge into eligible corporation-owned stacks in this structure's inventory.");
                }
                var pilot = pilotSource ? world.Pilots.Find(pilotId) ?? throw new InvalidDataException("Unknown pilot.") : null;
                if (operations.Any(operation => items[operation.SourceItemId].LocationId != sourceLocationId))
                {
                    throw new InvalidDataException("The selected source stacks are unavailable in this inventory.");
                }
                if (!pilotSource && sourceLocationId != structure.Id)
                {
                    throw new InvalidDataException("Merge corporation-owned stacks from this structure's inventory.");
                }
                if (pilotSource)
                {
                    foreach (var operation in operations)
                    {
                        _ = AccessibleItem(world, pilot!, structure, operation.SourceItemId);
                    }
                }
                if (
                    world.Set<OwnedItem>().Any(item => Enumerable.Contains(ids, item.LocationId))
                    || world.Ships.Any(ship => ship.StoredInId != null && Enumerable.Contains(ids, ship.StoredInId.Value))
                    || world
                        .Set<IndustryJob>()
                        .Any(job => job.Status == IndustryJobStatus.Installed && Enumerable.Contains(ids, job.BlueprintId))
                )
                {
                    throw new InvalidDataException("Occupied containers and installed blueprints cannot be merged.");
                }
                foreach (var operation in operations)
                {
                    var source = items[operation.SourceItemId];
                    var target = items[operation.TargetItemId];
                    if (source.VolumeOverride != target.VolumeOverride || !pilotSource && source.FlagId != target.FlagId)
                    {
                        throw new InvalidDataException(
                            "Merge stacks with matching metadata; corporation stacks must be in the same inventory bay."
                        );
                    }
                    if (pilotSource)
                    {
                        CheckPersonalStructureStackDestination(world, catalog, structure, pilot!, source, target, operation.Quantity);
                    }
                    var quantities = InventoryStackRules.Merge(
                        PilotInventoryStore.Read(catalog, source) with
                        {
                            OwnerId = target.OwnerId,
                        },
                        PilotInventoryStore.Read(catalog, target),
                        operation.Quantity
                    );
                    source.Quantity = quantities.Source;
                    target.Quantity = quantities.Target;
                    if (quantities.Source == 0)
                    {
                        world.Remove(source);
                    }
                }
                return Snapshot(world, catalog, structure, now);
            }
        ).Changes;

    private static void CheckPersonalStructureStackDestination(
        WorldAction world,
        CatalogDbContext catalog,
        SavedStructure structure,
        Pilot pilot,
        OwnedItem source,
        OwnedItem target,
        int quantity
    )
    {
        if (target.FlagId == (int)InventoryFlag.FighterBay)
        {
            throw new InvalidDataException("Move Standup fighters through the structure fighter bay.");
        }
        if (target.FlagId == (int)InventoryFlag.Cargo)
        {
            if (pilot.ActiveShip.StructureId != structure.Id || pilot.ActiveShip.Position is not null)
            {
                throw new InvalidDataException("Dock in the structure before moving or reloading its ammunition.");
            }
            if (catalog.RequireItem(source.TypeId).CategoryId != (int)InventoryCategory.Charge)
            {
                throw new InvalidDataException("The structure ammunition bay accepts charges and scripts.");
            }
            return;
        }
        if (target.FlagId != StructureRules.FuelBayFlag)
        {
            return;
        }

        var type = catalog.RequireItem(source.TypeId);
        var profile = StructureCatalog.Require(catalog, structure.TypeId);
        if (!MetenoxRules.AcceptsFuel(profile.Family, source.TypeId, type.GroupId))
        {
            throw new InvalidDataException("The structure fuel bay accepts fuel blocks.");
        }
        double used = world
            .Filter<OwnedItem>(item => item.LocationId == structure.Id && item.FlagId == StructureRules.FuelBayFlag)
            .AsEnumerable()
            .Sum(item => PilotInventoryStore.Volume(catalog, item.TypeId) * item.Quantity);
        if (used + PilotInventoryStore.Volume(catalog, source.TypeId) * quantity > profile.FuelCapacity)
        {
            throw new InvalidDataException("The structure fuel bay does not have enough space.");
        }
    }
}
