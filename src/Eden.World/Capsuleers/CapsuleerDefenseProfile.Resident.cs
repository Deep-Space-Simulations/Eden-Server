using Eden.Data.World.Capsuleers;
using Eden.Data.World.Fittings;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Drones;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Ships;
using Eden.World.Ammunition;
using Eden.World.Catalog;
using Eden.World.Combat;
using Eden.World.Combat.Weapons;
using Eden.World.Drones;
using Eden.World.Fittings;
using Eden.World.Inventory;
using Eden.World.Runtime.Economy;
using Eden.World.Skills;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Capsuleers;

internal sealed partial record CapsuleerDefenseProfile
{
    // Keep an empty weapon in combat planning through the last shot's cooldown.
    // The projected charge never enters the inventory or the fitted ship cache.
    private static (OwnedItem Charge, FittingCalculation Fit)? ReserveCharge(
        WorldAction world,
        CatalogDbContext catalog,
        long pilotId,
        long ship,
        CapsuleerDefenseEquipment module,
        OwnedItem[] cargo
    )
    {
        int rounds = Math.Max(1, (int)module.Attributes.GetValueOrDefault(DogmaAttributeId.ChargeRate));
        int members = PilotWeaponBankStore.Members(world, ship, module.Item.Id).Length;
        var candidates = cargo
            .Where(item => item.FlagId == (int)InventoryFlag.Cargo && item.Quantity > 0)
            .OrderBy(item => item.Id)
            .GroupBy(item => item.TypeId);
        foreach (var stacks in candidates)
        {
            int type = stacks.Key;
            if (
                catalog.FittingType(type) is not { CategoryId: (int)InventoryCategory.Charge } charge
                || !PilotAmmunitionStore.CompatibleCharge(catalog, module.Item.TypeId, type)
                || module.Effect == DogmaEffect.UseMissiles && FittingCatalog.DefaultEffect(catalog, type) != DogmaEffect.MissileLaunching
            )
            {
                continue;
            }
            bool crystal = Eden.Gameplay.Ammunition.AmmunitionDefinitions.IsCrystalGroup(charge.GroupId);
            double volume = PilotInventoryStore.Volume(catalog, type);
            if (
                volume <= 0
                || (catalog.RequireItem(module.Item.TypeId).Capacity ?? 0) + InventoryDefinitions.ResourceTolerance < volume * rounds
                || stacks.Any(item => item.Singleton && !crystal)
                || stacks.Sum(item => (long)item.Quantity) < (long)members * rounds
            )
            {
                continue;
            }
            try
            {
                PilotSkillReader.CheckRequirements(world, catalog, pilotId, type);
                var proposed = new OwnedItem
                {
                    Id = stacks.First().Id,
                    TypeId = type,
                    OwnerId = pilotId,
                    LocationId = module.Item.Id,
                    FlagId = (int)InventoryFlag.Cargo,
                    Quantity = rounds,
                };
                var fit = FittingCalculation.Read(
                    world,
                    catalog,
                    world.Pilots.Find(pilotId)!,
                    world.Ships.Find(ship)!,
                    proposedCharge: proposed
                );
                return (proposed, fit);
            }
            catch (InvalidDataException)
            {
                // Skip unusable charges without hiding the next compatible type.
            }
        }
        return null;
    }

    private static RattingWeapon[] ReadRatting(
        WorldAction world,
        CatalogDbContext catalog,
        long pilotId,
        long ship,
        FittingCalculation fit,
        CapsuleerDefenseEquipment[] modules
    )
    {
        List<RattingWeapon> result = [];
        var cargo = world.Filter<OwnedItem>(i => i.LocationId == ship).Where(i => i.OwnerId == pilotId).ToArray();
        for (int index = 0; index < modules.Length; index++)
        {
            var module = modules[index];
            if (module.Item.GroupId == Eden.Gameplay.Propulsion.InterdictionRules.LauncherGroup)
            {
                continue;
            }
            bool missile = module.Effect == DogmaEffect.UseMissiles;
            if (!missile && module.Effect is not (DogmaEffect.LaserFired or DogmaEffect.ProjectileFired))
            {
                continue;
            }
            var charge = world.Filter<OwnedItem>(i => i.LocationId == module.Item.Id).SingleOrDefault();
            var weaponFit = fit;
            int loaded = charge?.Quantity ?? 0;
            if (charge is null && module.Item.TypeId != (int)CombatWeaponType.CivilianGatlingRailgun)
            {
                if (ReserveCharge(world, catalog, pilotId, ship, module, cargo) is not { } reserve)
                {
                    continue;
                }
                (charge, weaponFit) = reserve;
                modules[index] = module with { ReloadTypeId = charge.TypeId };
            }
            var attributes = ReferenceEquals(weaponFit, fit) ? module.Attributes : weaponFit.Graph.Attributes(module.Item.Id);
            var damage = charge is null ? attributes : weaponFit.Graph.Attributes(charge.Id);
            double cycle = attributes.GetValueOrDefault(DogmaAttributeId.WeaponCycleTime);
            if (cycle <= 0)
            {
                continue;
            }
            MissileWarhead? warhead = null;
            double range = attributes.GetValueOrDefault(DogmaAttributeId.MaxRange);
            DamageVector vector;
            try
            {
                if (missile)
                {
                    warhead = MissileRules.Warhead(damage, fit.Graph.Read(pilotId, DogmaAttributeId.MissileDamageMultiplier));
                    vector = warhead.Damage;
                    range = MissileChargeCatalog.Drive(catalog, charge!.TypeId, damage).NominalRange;
                }
                else
                {
                    vector = new DamageVector(
                        damage.GetValueOrDefault(DogmaAttributeId.EmDamage),
                        damage.GetValueOrDefault(DogmaAttributeId.ExplosiveDamage),
                        damage.GetValueOrDefault(DogmaAttributeId.KineticDamage),
                        damage.GetValueOrDefault(DogmaAttributeId.ThermalDamage)
                    ).Scale(attributes.GetValueOrDefault(DogmaAttributeId.DamageMultiplier));
                }
            }
            catch (InvalidDataException)
            {
                continue;
            }
            int rounds = Math.Max(1, (int)attributes.GetValueOrDefault(DogmaAttributeId.ChargeRate));
            bool crystal =
                charge is not null
                && Eden.Gameplay.Ammunition.AmmunitionDefinitions.IsCrystalGroup(catalog.RequireItem(charge.TypeId).GroupId);
            int shots =
                charge is null || crystal
                    ? int.MaxValue
                    : checked(
                        (int)
                            Math.Min(
                                int.MaxValue,
                                (
                                    loaded
                                    + cargo
                                        .Where(i => i.FlagId == (int)InventoryFlag.Cargo && i.TypeId == charge.TypeId)
                                        .Sum(i => i.Quantity)
                                ) / rounds
                            )
                    );
            if (crystal && damage.GetValueOrDefault(DogmaAttributeId.CrystalsGetDamaged) > 0)
            {
                double wear = damage.GetValueOrDefault(DogmaAttributeId.CrystalVolatilityDamage);
                shots = wear > 0 ? (int)Math.Max(0, Math.Floor((1 - charge!.CrystalDamage) / wear)) : 0;
            }
            double roundVolume =
                charge is not null && !crystal && module.Effect == DogmaEffect.ProjectileFired
                    ? PilotInventoryStore.Volume(catalog, charge.TypeId)
                    : 0;
            int magazineShots =
                roundVolume > 0
                    ? (int)
                        Math.Floor(
                            (catalog.RequireItem(module.Item.TypeId).Capacity ?? 0) / roundVolume + InventoryDefinitions.ResourceTolerance
                        ) / rounds
                    : 0;
            result.Add(
                new(
                    new(
                        module.Item.Id,
                        module.Item.TypeId,
                        charge?.TypeId ?? 0,
                        vector,
                        cycle,
                        range,
                        attributes.GetValueOrDefault(DogmaAttributeId.AccuracyFalloff),
                        attributes.GetValueOrDefault(DogmaAttributeId.TrackingSpeed),
                        attributes.GetValueOrDefault(DogmaAttributeId.WeaponSignatureResolution),
                        attributes.GetValueOrDefault(DogmaAttributeId.CapacitorNeed)
                    ),
                    shots,
                    warhead,
                    crystal ? 0 : loaded / rounds
                )
                {
                    MagazineShots = magazineShots,
                    ReloadSeconds = magazineShots > 0 ? attributes.GetValueOrDefault(DogmaAttributeId.ReloadTime) / 1000 : 0,
                }
            );
        }
        if (DroneRules.SupportsHull(world.Ships.Find(ship)!.TypeId))
        {
            double bandwidth = fit.Graph.Read(ship, DogmaAttributeId.DroneBandwidth);
            int remaining = DroneCatalog.ControlLimit(fit);
            foreach (var stack in cargo.Where(i => i.FlagId == (int)InventoryFlag.DroneBay).OrderBy(i => i.Id))
            {
                try
                {
                    PilotSkillReader.CheckRequirements(world, catalog, pilotId, stack.TypeId);
                    var drone = DroneCatalog.Skilled(world, catalog, pilotId, stack.TypeId);
                    int count = (int)Math.Min(stack.Quantity, Math.Min(remaining, Math.Floor(bandwidth / drone.Bandwidth)));
                    if (count > 0 && drone.Kind != CombatDroneKind.Sentry)
                    {
                        result.Add(
                            new(
                                new(
                                    -stack.Id,
                                    stack.TypeId,
                                    0,
                                    drone.Damage.Scale(count),
                                    drone.CycleMilliseconds,
                                    drone.Optimal,
                                    drone.Falloff,
                                    drone.Tracking,
                                    drone.SignatureReference,
                                    0
                                ),
                                int.MaxValue
                            )
                            {
                                DroneControlRange = fit.Graph.Read(pilotId, DogmaAttributeId.DroneControlDistance),
                                DroneSpeed = drone.MaximumSpeed,
                                DroneOrbitSpeed = drone.OrbitSpeed,
                            }
                        );
                        remaining -= count;
                        bandwidth -= count * drone.Bandwidth;
                    }
                }
                catch (InvalidDataException)
                {
                    // Unsupported drones never count toward capability.
                }
            }
        }
        return result.ToArray();
    }

    internal static CapsuleerDefenseProfile Read(
        WorldAction world,
        CatalogDbContext catalog,
        long pilotId,
        FittingCalculation? fit = null,
        Ship? ship = null
    )
    {
        var pilot = world.Pilots.Single(value => value.Id == pilotId);
        ship ??= pilot.ActiveShip;
        fit ??= FittingCalculation.Read(world, catalog, pilot, ship);
        var active = world
            .Set<ActiveFittedModule>()
            .Where(module => module.ShipId == ship.Id && module.ExpiresAt == 0)
            .Select(module => module.ModuleId)
            .ToHashSet();
        bool Usable(InventoryItem item)
        {
            try
            {
                PilotSkillReader.CheckRequirements(world, catalog, pilotId, item.TypeId);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }
        var modules = fit
            .Modules.Where(module => module.Item.Online && Usable(PilotInventoryStore.Read(catalog, module.Item)))
            .OrderBy(module => module.Item.FlagId)
            .Select(module => new CapsuleerDefenseEquipment(
                PilotInventoryStore.Read(catalog, module.Item),
                FittingCatalog.DefaultEffect(catalog, module.Item.TypeId) ?? DogmaEffect.Online,
                fit.Graph.Attributes(module.Item.Id),
                Enumerable.Contains(active, module.Item.Id)
            )
            {
                Overload = HeatProfile(catalog, fit, module.Item.TypeId),
            })
            .ToArray();
        bool rookieCombat = false;
        bool miningFit = modules.Any(module => module.Effect == DogmaEffect.MiningLaser);
        bool combat = rookieCombat || (!miningFit && CapsuleerPatrolFit.CombatHull(catalog, ship.TypeId));
        return new CapsuleerDefenseProfile(combat, modules)
        {
            RattingWeapons = ReadRatting(world, catalog, pilotId, ship.Id, fit, modules),
            TargetRange = fit.Graph.Read(ship.Id, DogmaAttributeId.MaxTargetRange),
            ShipAttributes = PilotFittingStore.ShipAttributes(world, catalog, pilot, ship, calculation: fit),
        };
    }
}
