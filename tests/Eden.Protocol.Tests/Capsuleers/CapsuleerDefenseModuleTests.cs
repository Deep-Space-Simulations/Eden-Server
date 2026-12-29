using Eden.Data.World.Combat;
using Eden.Data.World.Fittings;
using Eden.Data.World.Inventory;
using Eden.Data.World.Propulsion;
using Eden.Gameplay.Ammunition;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Propulsion;
using Eden.Gameplay.Targeting;
using Eden.Gameplay.Thermal;
using Eden.Infrastructure.Diagnostics;
using Eden.Protocol.Flight;
using Eden.Protocol.Tests.Persistence;
using Eden.World.Capsuleers;
using Eden.World.Catalog;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Eden.Protocol.Tests.Persistence.PassiveFittingTests.Fixture;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class CapsuleerDefenseModuleTests
{
    private const long Enemy = 90000002;
    private const long EnemyShip = 1000000000002;
    private const int System = 30000142;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefenseChangesOwnedAmmunitionPaysReloadAndDoesNotRepeatIt(bool bank)
    {
        using Fixture f = Prepare(561, DogmaEffect.ProjectileFired);
        long module = f.Fit(561);
        long[] modules = bank ? [module, f.Fit(561)] : [module];
        const int ownedRounds = 2000;
        long iron = f.Grant((int)HybridChargeType.IronSmall, ownedRounds);
        long antimatter = f.Grant((int)HybridChargeType.AntimatterSmall, ownedRounds, cargo: true);
        var ammo = f.Db.Services.GetRequiredService<IPilotAmmunition>();
        ammo.Load(f.PilotId, f.ShipId, modules, [iron], f.StationId, f.Clock.Now);
        f.Clock.Milliseconds += 60_000;
        if (bank)
        {
            f.Db.Services.GetRequiredService<IPilotWeaponBanks>().Change(f.PilotId, f.ShipId, WeaponBankOperation.Link, module, modules[1]);
        }
        Space(f, DogmaEffect.ProjectileFired);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var defense = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var target = Assert.IsType<CapsuleerAttacker>(defense.PatrolTarget(pilot, EnemyShip, pilot.Position!, f.Clock.Now));
        var locks = f.Db.Services.GetRequiredService<IPilotTargetLocks>();
        locks.Add(f.ShipId, EnemyShip);
        CapsuleerDefenseState state = new() { ShipId = f.ShipId, Locks = [new(EnemyShip, f.Clock.Now)] };
        NavigationState navigation = new();
        var reloading = defense.Advance(pilot, navigation, state, f.Clock.Now, 0, [], proactive: target);
        var paid = Assert.Single(reloading.State!.Cycles, cycle => cycle.ModuleId == module);
        Assert.Equal(DogmaEffect.Online, paid.Effect);
        Assert.True(paid.ReadyAt > f.Clock.Now);
        var magazines = ammo.Read(f.PilotId, f.ShipId).ToArray();
        Assert.Equal(modules.Length, magazines.Length);
        Assert.All(
            magazines,
            magazine =>
            {
                Assert.Equal((int)HybridChargeType.AntimatterSmall, magazine.TypeId);
                Assert.True(magazine.Quantity > 0);
            }
        );
        Assert.All(
            reloading.State.Cycles.Where(cycle => modules.Contains(cycle.ModuleId)),
            cycle =>
            {
                Assert.Equal(DogmaEffect.Online, cycle.Effect);
                Assert.False(cycle.Unavailable);
                Assert.Equal(paid.ReadyAt, cycle.ReadyAt);
            }
        );
        int remaining = f.Inventory.List(f.PilotId, f.ShipId).Where(item => item.Id == antimatter).Sum(item => item.Quantity);
        Assert.Equal(ownedRounds, remaining + magazines.Sum(magazine => magazine.Quantity));
        var duplicate = defense.Advance(reloading.Pilot, navigation, reloading.State, f.Clock.Now, 0, [], proactive: target);
        Assert.Equal(paid.ReadyAt, Assert.Single(duplicate.State!.Cycles, cycle => cycle.ModuleId == module).ReadyAt);
        Assert.Equal(magazines, ammo.Read(f.PilotId, f.ShipId));
        f.Clock.Milliseconds += (paid.ReadyAt - f.Clock.Now) / TimeSpan.TicksPerMillisecond + 1;
        var shooting = defense.Advance(duplicate.Pilot, navigation, duplicate.State, f.Clock.Now, 0, [], proactive: target);
        Assert.Equal(DogmaEffect.ProjectileFired, Assert.Single(shooting.State!.Cycles, cycle => cycle.ModuleId == module).Effect);
        Assert.All(
            modules,
            id =>
                Assert.True(
                    ammo.Read(f.PilotId, f.ShipId).Single(magazine => magazine.ModuleId == id).Quantity
                        < magazines.Single(magazine => magazine.ModuleId == id).Quantity
                )
        );
        Assert.True(Assert.Single(shooting.State.Budgets, budget => budget.ModuleId == module).AmmoCheckAt > f.Clock.Now);
    }

    [Theory]
    [InlineData(true, false, 40)]
    [InlineData(false, false, 40)]
    [InlineData(true, true, 40)]
    [InlineData(true, true, 1)]
    public async Task DefenseChoosesMissileApplicationAndPaysOnlyOneOwnedReload(bool smallMovingTarget, bool bank, int precisionRounds)
    {
        // Build 3662168's Tech II light launcher and its high-damage and application warheads.
        const int launcherType = 2404;
        const int fury = 24495;
        const int precision = 24501;
        using Fixture f = Prepare(launcherType, DogmaEffect.UseMissiles);
        if (bank)
        {
            using var edit = new CatalogDbContext(f.CatalogPath, writable: true);
            edit.Database.ExecuteSql($"INSERT OR REPLACE INTO TypeAttribute VALUES (601,{(int)DogmaAttributeId.LauncherSlotsLeft},2)");
        }
        f.Train((int)MissileSkill.LightMissiles, 5);
        long module = f.Fit(launcherType);
        long[] modules = bank ? [module, f.Fit(launcherType)] : [module];
        long ship = f.ShipId;
        long furyStock = f.Grant(fury, 200);
        if (precisionRounds > 1)
        {
            f.Grant(precision, precisionRounds / 2, cargo: true);
        }
        f.Grant(precision, precisionRounds - precisionRounds / 2, cargo: true);
        var ammo = f.Db.Services.GetRequiredService<IPilotAmmunition>();
        ammo.Load(f.PilotId, ship, modules, [furyStock], f.StationId, f.Clock.Now);
        var original = ammo.Read(f.PilotId, ship).OrderBy(magazine => magazine.ModuleId).ToArray();
        Assert.Equal(modules.Length, original.Length);
        f.Clock.Milliseconds += 60_000;
        if (bank)
        {
            f.Db.Services.GetRequiredService<IPilotWeaponBanks>().Change(f.PilotId, ship, WeaponBankOperation.Link, module, modules[1]);
        }
        Space(f, DogmaEffect.UseMissiles);
        var defense = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        var missiles = f.Db.Services.GetRequiredService<IPilotMissiles>();
        var locks = f.Db.Services.GetRequiredService<IPilotTargetLocks>();
        bool switchAmmo = smallMovingTarget && precisionRounds >= modules.Length;
        long ready;
        Magazine[] paidMagazines;
        CapsuleerDefenseState pending;
        using (LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { }))
        {
            var pilot = f.Db.Store.FindPilot(1000001)!;
            locks.Add(ship, EnemyShip);
            var state = new CapsuleerDefenseState { ShipId = ship, Locks = [new(EnemyShip, f.Clock.Now)] };
            var first = defense.Advance(pilot, new(), state, f.Clock.Now, 0, [], proactive: Target(pilot));
            if (!switchAmmo)
            {
                AssertVolley(first, fury, original);
                Assert.Equal(precisionRounds, CargoRounds(precision));
                Assert.Equal(0, CargoRounds(fury));
                return;
            }

            pending = Assert.IsType<CapsuleerDefenseState>(first.State);
            ready = f.Clock.Now + TimeSpan.FromSeconds(10).Ticks;
            var cycles = pending.Cycles.Where(cycle => modules.Contains(cycle.ModuleId)).ToArray();
            Assert.Equal(modules.Length, cycles.Length);
            Assert.All(
                cycles,
                cycle =>
                {
                    Assert.Equal(DogmaEffect.Online, cycle.Effect);
                    Assert.Equal(ready, cycle.ReadyAt);
                }
            );
            paidMagazines = ammo.Read(f.PilotId, ship).OrderBy(magazine => magazine.ModuleId).ToArray();
            Assert.Equal(modules.Length, paidMagazines.Length);
            Assert.All(paidMagazines, magazine => Assert.Equal((precision, ready), (magazine.TypeId, magazine.ReadyAt)));
            Assert.Equal(precisionRounds, paidMagazines.Sum(magazine => magazine.Quantity));
            Assert.Equal(0, CargoRounds(precision));
            Assert.Equal(original.Sum(magazine => magazine.Quantity), CargoRounds(fury));
            _ = defense.Advance(first.Pilot, new(), pending, f.Clock.Now, 0, [], proactive: Target(first.Pilot));
            Assert.Equal(paidMagazines, ammo.Read(f.PilotId, ship).OrderBy(magazine => magazine.ModuleId));
            Assert.Empty(missiles.List(System));
            await live.FlushAsync();
        }

        using (LiveWorld reopened = new(new(f.Db.Path), f.Clock, _ => { }))
        {
            var pilot = f.Db.Store.FindPilot(1000001)!;
            locks.Add(ship, EnemyShip);
            Assert.Equal(paidMagazines, ammo.Read(f.PilotId, ship).OrderBy(magazine => magazine.ModuleId));
            _ = defense.Advance(pilot, new(), pending, f.Clock.Now, 0, [], proactive: Target(pilot));
            Assert.Empty(missiles.List(System));
            f.Clock.Milliseconds += (ready - f.Clock.Now) / TimeSpan.TicksPerMillisecond;
            var firing = defense.Advance(pilot, new(), pending, f.Clock.Now, 10, [], proactive: Target(pilot));
            AssertVolley(firing, precision, paidMagazines);
            Assert.Equal(original.Sum(magazine => magazine.Quantity), CargoRounds(fury));
        }

        CapsuleerAttacker Target(DockedPilot pilot)
        {
            var target = Assert.IsType<CapsuleerAttacker>(defense.PatrolTarget(pilot, EnemyShip, pilot.Position!, f.Clock.Now));
            return target with
            {
                Signature = smallMovingTarget ? 20 : 200,
                Velocity = smallMovingTarget ? new SpacePosition(0, 900, 0) : SpacePosition.Zero,
            };
        }

        int CargoRounds(int type) =>
            f
                .Inventory.List(f.PilotId, ship)
                .Where(item => item.LocationId == ship && item.TypeId == type && item.FlagId == (int)InventoryFlag.Cargo)
                .Sum(item => item.Quantity);

        void AssertVolley(CapsuleerDefenseResult turn, int charge, Magazine[] before)
        {
            var cycles = turn.State!.Cycles.Where(cycle => modules.Contains(cycle.ModuleId)).ToArray();
            Assert.Equal(modules.Length, cycles.Length);
            Assert.All(cycles, cycle => Assert.Equal((DogmaEffect.UseMissiles, charge), (cycle.Effect, cycle.ChargeTypeId)));
            var projectiles = missiles.List(System);
            Assert.Equal(modules.Length, projectiles.Count);
            Assert.All(projectiles, projectile => Assert.Equal((charge, EnemyShip), (projectile.TypeId, projectile.TargetId)));
            var remaining = ammo.Read(f.PilotId, ship).OrderBy(magazine => magazine.ModuleId);
            Assert.Equal(before.Select(magazine => magazine.Quantity - 1), remaining.Select(magazine => magazine.Quantity));
            Assert.All(remaining, magazine => Assert.Equal(charge, magazine.TypeId));
        }
    }

    [Theory]
    [InlineData(1877, 27371, 27371, 1, false, 1)]
    [InlineData(1877, 27371, 27371, 5, false, 20)]
    [InlineData(1877, 27371, 27361, 2, true, 1)]
    [InlineData(561, (int)HybridChargeType.IronSmall, (int)HybridChargeType.AntimatterSmall, 1, false, 1)]
    public void LastVolleyKeepsTackleUntilCompatibleCargoIsExhausted(int type, int initial, int spare, int count, bool bank, int rounds)
    {
        var effect = type == 1877 ? DogmaEffect.UseMissiles : DogmaEffect.ProjectileFired;
        using Fixture f = Prepare(type, effect, tackle: true);
        if (count > 1)
        {
            using var edit = new CatalogDbContext(f.CatalogPath, writable: true);
            edit.Database.ExecuteSql(
                $"INSERT OR REPLACE INTO TypeAttribute VALUES (601,{(int)DogmaAttributeId.LauncherSlotsLeft},{count})"
            );
        }
        f.Train((int)MissileSkill.LightMissiles, 5);
        long point = f.Fit(3242);
        var guns = Enumerable.Range(0, count).Select(_ => f.Fit(type)).ToArray();
        var ammo = f.Db.Services.GetRequiredService<IPilotAmmunition>();
        foreach (long gun in guns)
        {
            ammo.Load(f.PilotId, f.ShipId, [gun], [f.Grant(initial)], f.StationId, f.Clock.Now);
            f.Grant(spare, rounds, cargo: true);
        }
        long incompatible = f.Grant(3554, 10, cargo: true);
        f.Clock.Milliseconds += 60_000;
        if (bank)
        {
            f.Db.Services.GetRequiredService<IPilotWeaponBanks>().Change(f.PilotId, f.ShipId, WeaponBankOperation.Link, guns[0], guns[1]);
        }
        Space(f, effect);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var defense = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var target = Assert.IsType<CapsuleerAttacker>(defense.PatrolTarget(pilot, EnemyShip, pilot.Position!, f.Clock.Now));
        var locks = f.Db.Services.GetRequiredService<IPilotTargetLocks>();
        locks.Add(f.ShipId, EnemyShip);
        NavigationState navigation = new();
        CapsuleerDefenseState state = new()
        {
            ShipId = f.ShipId,
            Locks = [new(EnemyShip, f.Clock.Now)],
            Budgets = guns.Select(id => new CapsuleerModuleBudget(id) { AmmoCheckAt = f.Clock.Now + TimeSpan.FromMinutes(2).Ticks })
                .ToArray(),
        };
        var fired = defense.Advance(pilot, navigation, state, f.Clock.Now, 1, [], proactive: target);
        var shots = fired.State!.Cycles.Where(cycle => guns.Contains(cycle.ModuleId)).ToArray();
        Assert.Equal(guns.Length, shots.Length);
        Assert.All(shots, shot => Assert.Equal(effect, shot.Effect));
        var waiting = defense.Advance(fired.Pilot, navigation, fired.State, f.Clock.Now, 1, [], proactive: target);
        Assert.False(waiting.Escape);
        var profile = defense.Profile(f.PilotId);
        Assert.True(profile.HasDamage);
        Assert.Equal(count, profile.RattingWeapons.Count(w => w.AvailableShots > 0 && guns.Contains(w.Weapon.ItemId)));
        Assert.Empty(ammo.Read(f.PilotId, f.ShipId));
        f.Clock.Milliseconds += (shots.Max(shot => shot.ReadyAt) - f.Clock.Now) / TimeSpan.TicksPerMillisecond + 1;
        var loading = defense.Advance(waiting.Pilot, navigation, waiting.State, f.Clock.Now, 10, [], proactive: target);
        Assert.False(loading.Escape);
        var magazines = ammo.Read(f.PilotId, f.ShipId).OrderBy(m => m.ModuleId).ToArray();
        Assert.Equal(guns.Length, magazines.Length);
        long ready = magazines[0].ReadyAt;
        Assert.True(ready > f.Clock.Now);
        Assert.All(magazines, mag => Assert.Equal((spare, rounds, ready), (mag.TypeId, mag.Quantity, mag.ReadyAt)));
        Assert.DoesNotContain(
            f.Inventory.List(f.PilotId, f.ShipId),
            item => item.FlagId == (int)InventoryFlag.Cargo && item.TypeId == spare
        );
        f.Clock.Milliseconds += (ready - f.Clock.Now) / TimeSpan.TicksPerMillisecond - 1;
        var pending = defense.Advance(loading.Pilot, navigation, loading.State, f.Clock.Now, 11, [], proactive: target);
        Assert.False(pending.Escape);
        Assert.True(locks.Contains(f.ShipId, EnemyShip));
        Assert.Contains(pending.State!.Cycles, c => c.ModuleId == point && c.Effect == DogmaEffect.WarpDisruptor);
        Assert.All(
            guns,
            gun => Assert.Contains(pending.State.Cycles, c => c.ModuleId == gun && c.Effect == DogmaEffect.Online && c.ReadyAt == ready)
        );
        Assert.Equal(magazines, ammo.Read(f.PilotId, f.ShipId).OrderBy(m => m.ModuleId));
        f.Clock.Milliseconds++;
        var resumed = defense.Advance(pending.Pilot, navigation, pending.State, f.Clock.Now, 12, [], proactive: target);
        Assert.All(
            guns,
            gun => Assert.Contains(resumed.State!.Cycles, c => c.ModuleId == gun && c.Effect == effect && c.ChargeTypeId == spare)
        );
        Assert.Equal(10, Assert.Single(f.Inventory.List(f.PilotId, f.ShipId), i => i.Id == incompatible).Quantity);
        if (rounds > 1)
        {
            Assert.Equal(count * (rounds - 1), ammo.Read(f.PilotId, f.ShipId).Sum(m => m.Quantity));
            return;
        }
        Assert.Empty(ammo.Read(f.PilotId, f.ShipId));
        f.Clock.Milliseconds += 60_000;
        var empty = defense.Advance(resumed.Pilot, navigation, resumed.State, f.Clock.Now, 72, [], proactive: target);
        empty = defense.Advance(empty.Pilot, navigation, empty.State, f.Clock.Now, 72, [], proactive: target);
        Assert.True(empty.Escape);
        Assert.Equal(10, Assert.Single(f.Inventory.List(f.PilotId, f.ShipId), i => i.Id == incompatible).Quantity);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ScrambledLauncherKeepsFiringOnSkillGrantedHull(bool overload, bool heatAhead)
    {
        using Fixture f = Prepare(1877, DogmaEffect.UseMissiles, tackle: true, heat: true);
        f.Train(OverloadRules.ThermodynamicsSkill, 3);
        f.Train((int)DefenseSkill.Mechanics, 5);
        f.Train((int)MissileSkill.LightMissiles, 5);
        long gun = f.Fit(1877);
        long tackle = f.Grant(447);
        var ammo = f.Db.Services.GetRequiredService<IPilotAmmunition>();
        ammo.Load(f.PilotId, f.ShipId, [gun], [f.Grant(27371, 20)], f.StationId, f.Clock.Now);
        f.Grant(27371, 20, cargo: true);
        f.Clock.Milliseconds += 60_000;
        Space(f, DogmaEffect.UseMissiles);
        var health = f.Db.Services.GetRequiredService<IPilotHealth>();
        double hull = health.Read(f.PilotId, f.Clock.Now).Defense.Structure;
        using (WorldDbContext world = new(f.Db.Path))
        {
            world.Set<ShipHealthState>().Find(f.ShipId)!.StructureDamage = hull * .95;
            world.SaveChanges();
        }
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var defense = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var target = Assert.IsType<CapsuleerAttacker>(defense.PatrolTarget(pilot, EnemyShip, pilot.Position!, f.Clock.Now));
        void Scramble()
        {
            using var tx = live.Economy.Begin(new(pilots: [Enemy], ships: [EnemyShip, pilot.ShipId]));
            tx.Add(
                new WorldTackle
                {
                    ModuleId = tackle,
                    PilotId = Enemy,
                    SourceShipId = EnemyShip,
                    TargetId = pilot.ShipId,
                    SystemId = System,
                    TargetKind = TackleTargetKind.Ship,
                    StartedAt = f.Clock.Now,
                    ExpiresAt = f.Clock.Now + TimeSpan.TicksPerMinute,
                    Effect = DogmaEffect.WarpScrambler,
                    TypeId = 447,
                    Strength = 2,
                    MwdBlock = 1,
                }
            );
            tx.Commit();
        }
        Scramble();
        f.Db.Services.GetRequiredService<IPilotTargetLocks>().Add(f.ShipId, EnemyShip);
        NavigationState navigation = new();
        CapsuleerDefenseState state = new()
        {
            ShipId = f.ShipId,
            Locks = [new(EnemyShip, f.Clock.Now)],
            Budgets = [new CapsuleerModuleBudget(gun, overload ? 0 : PvpResources.MaximumHeatedCycles) { AmmoCheckAt = long.MaxValue }],
        };
        var first = defense.Advance(pilot, navigation, state, f.Clock.Now, 1, [], proactive: target);
        Assert.True(first.Escape);
        Assert.True(first.WarpBlocked);
        var shot = Assert.Single(first.State!.Cycles, c => c.ModuleId == gun);
        Assert.Equal(DogmaEffect.UseMissiles, shot.Effect);
        Assert.Equal(19, Assert.Single(ammo.Read(f.PilotId, f.ShipId)).Quantity);
        if (overload)
        {
            Assert.Equal(1, Assert.Single(first.State.Budgets, b => b.ModuleId == gun).HeatedCycles);
        }
        else
        {
            // A reacquired target can have a fresh defense state before the paid cycle expires.
            var early = defense.Advance(first.Pilot, navigation, state, f.Clock.Now, 2, [], proactive: target);
            var pending = Assert.Single(early.State!.Cycles, c => c.ModuleId == gun);
            Assert.False(pending.Unavailable);
            Assert.InRange(pending.ReadyAt, f.Clock.Now + 1, shot.ReadyAt);
            var magazine = Assert.Single(ammo.Read(f.PilotId, f.ShipId));
            Assert.Equal(19, magazine.Quantity);
            Assert.Equal(0, magazine.ReadyAt);
            first = early;
        }
        f.Clock.Milliseconds += (shot.ReadyAt - f.Clock.Now) / TimeSpan.TicksPerMillisecond + 1;
        long tick = f.Clock.Now;
        if (heatAhead)
        {
            f.Clock.Milliseconds += 50;
            f.Db.Services.GetRequiredService<IPilotShipHeat>().Read(f.PilotId, f.ShipId, f.Clock.Now);
        }
        var second = defense.Advance(first.Pilot, navigation, first.State, tick, 5, [], proactive: target);
        Assert.Contains(second.State!.Cycles, c => c.ModuleId == gun && c.Effect == DogmaEffect.UseMissiles);
        if (overload)
        {
            Assert.Equal(2, Assert.Single(second.State.Budgets, b => b.ModuleId == gun).HeatedCycles);
        }
        Assert.Equal(18, Assert.Single(ammo.Read(f.PilotId, f.ShipId)).Quantity);
        var paid = Assert.Single(second.State.Cycles, cycle => cycle.ModuleId == gun);
        using (var tx = live.Economy.Begin(new(pilots: [Enemy], ships: [EnemyShip, pilot.ShipId])))
        {
            tx.Remove(tx.Set<WorldTackle>().Find(tackle)!);
            tx.Commit();
        }
        var free = defense.Advance(second.Pilot, navigation, second.State, f.Clock.Now, 5, [], proactive: target);
        Assert.True(free.Escape);
        Assert.False(free.WarpBlocked);
        var cooldown = Assert.Single(free.State!.Cycles, cycle => cycle.ModuleId == gun);
        Assert.Equal(DogmaEffect.Online, cooldown.Effect);
        Assert.Equal(0, cooldown.TargetId);
        Assert.Equal(paid.ReadyAt, cooldown.ReadyAt);
        Scramble();
        var trapped = defense.Advance(free.Pilot, navigation, free.State, f.Clock.Now, 5, [], proactive: target);
        Assert.True(trapped.WarpBlocked);
        Assert.Equal(cooldown, Assert.Single(trapped.State!.Cycles, cycle => cycle.ModuleId == gun));
        Assert.Equal(18, Assert.Single(ammo.Read(f.PilotId, f.ShipId)).Quantity);
        f.Clock.Milliseconds += (paid.ReadyAt - f.Clock.Now) / TimeSpan.TicksPerMillisecond + 1;
        var resumed = defense.Advance(trapped.Pilot, navigation, trapped.State, f.Clock.Now, 10, [], proactive: target);
        Assert.Contains(resumed.State!.Cycles, cycle => cycle.ModuleId == gun && cycle.Effect == DogmaEffect.UseMissiles);
        Assert.Equal(17, Assert.Single(ammo.Read(f.PilotId, f.ShipId)).Quantity);
    }

    [Fact]
    public void DefenseHeatsTackleThroughThePaidOwnerAndHonorsItsSavedBudget()
    {
        using Fixture f = Prepare(3242, DogmaEffect.WarpDisruptor);
        PassiveCatalogFixture.LoadOverload(f.CatalogPath);
        PassiveCatalogFixture.LoadWeaponTiers(f.CatalogPath);
        f.Train(OverloadRules.ThermodynamicsSkill, 3);
        long module = f.Fit(3242);
        long gun = f.Fit(561);
        long iron = f.Grant((int)HybridChargeType.IronSmall, 100);
        f.Db.Services.GetRequiredService<IPilotAmmunition>().Load(f.PilotId, f.ShipId, [gun], [iron], f.StationId, f.Clock.Now);
        f.Clock.Milliseconds += 60_000;
        Space(f, DogmaEffect.WarpDisruptor);
        var pilot = f.Db.Store.FindPilot(1000001)!;
        f.Db.Store.SetPosition(EnemyShip, pilot.Position! + new SpacePosition(22_000 + pilot.Flight.ShipRadius + 100, 0, 0), System);
        var contact = f.Db.Store.FindPilot(1000002)!;
        f.Db.Services.GetRequiredService<SharedSpace>().Publish(new(PilotContact.From(contact), SpacePosition.Zero, null, 0, null));
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var defense = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        var target = Assert.IsType<CapsuleerAttacker>(defense.PatrolTarget(pilot, EnemyShip, pilot.Position!, f.Clock.Now));
        var locks = f.Db.Services.GetRequiredService<IPilotTargetLocks>();
        locks.Add(f.ShipId, EnemyShip);
        CapsuleerDefenseState state = new() { ShipId = f.ShipId, Locks = [new(EnemyShip, f.Clock.Now)] };
        NavigationState navigation = new();
        var active = defense.Advance(pilot, navigation, state, f.Clock.Now, 0, [], proactive: target);
        var cycle = Assert.Single(active.State!.Cycles, cycle => cycle.ModuleId == module);
        Assert.Equal(DogmaEffect.WarpDisruptor, cycle.Effect);
        Assert.True(cycle.Tackle!.Range > 22_000);
        Assert.Equal(1, Assert.Single(active.State.Budgets, budget => budget.ModuleId == module).HeatedCycles);
        var heat = f.Db.Services.GetRequiredService<IPilotShipHeat>();
        var initialHeat = heat.Read(f.PilotId, f.ShipId, f.Clock.Now);
        Assert.Contains(initialHeat.Cycles, paid => paid.ModuleId == module && paid.CompletesAt == cycle.ReadyAt && paid.Absorption > 0);
        var duplicate = defense.Advance(active.Pilot, navigation, active.State, f.Clock.Now, 0, [], proactive: target);
        Assert.Equal(active.State.Budgets, duplicate.State!.Budgets);
        Assert.Contains(heat.Read(f.PilotId, f.ShipId, f.Clock.Now).Cycles, paid => paid.ModuleId == module);
        f.Clock.Milliseconds += (cycle.ReadyAt - f.Clock.Now) / TimeSpan.TicksPerMillisecond + 1;
        Assert.True(heat.Read(f.PilotId, f.ShipId, f.Clock.Now).Heat(ModuleRack.Medium) > 0);
        var exhausted = duplicate.State with { Budgets = [new(module, PvpResources.MaximumHeatedCycles)] };
        var cooled = defense.Advance(duplicate.Pilot, navigation, exhausted, f.Clock.Now, 0, [], proactive: target);
        Assert.DoesNotContain(module, f.Db.Services.GetRequiredService<IPilotOverloading>().Requested(f.PilotId, f.ShipId));
        Assert.DoesNotContain(cooled.State!.Cycles, current => current.ModuleId == module && current.Effect == DogmaEffect.WarpDisruptor);
        Assert.True(heat.Read(f.PilotId, f.ShipId, f.Clock.Now).Heat(ModuleRack.Medium) > 0);
    }

    [Fact]
    public void CombatTraceSuppressesPassiveRechargeAndReportsDamageAndManeuvers()
    {
        DamageVector resonance = new(1, 1, 1, 1);
        HullDefense defense = new(100, 200, 300, 100000, resonance, resonance, resonance);
        LiveHealth health = new(defense, new(50, 180, 300), 0);
        LiveCombatShip ship = new(
            1,
            2,
            1000044,
            601,
            System,
            SpacePosition.Zero,
            30,
            50000,
            200,
            100000,
            100,
            0,
            health,
            [],
            new Dictionary<long, LiveTurret>(),
            new Dictionary<long, IReadOnlyList<long>>(),
            419,
            40,
            new Dictionary<long, Eden.Gameplay.Characters.CombatParty>()
        );
        long now = TimeSpan.TicksPerSecond * 10;
        var status = new ShipHealth(ship.ShipId, defense, health.At(now));
        var line = CapsuleerDefense.Vitals(ship, status, now);
        Assert.Contains("cap=135.3 capMax=200.0 capPct=67.6", line);
        Assert.Contains("shield=67.6/100.0 shieldPct=67.6", line);
        Assert.Contains("armor=180.0/200.0 armorPct=90.0", line);
        Assert.Contains("hull=300.0/300.0 hullPct=100.0", line);
        CapsuleerDefense.CombatSample first = new(
            2,
            3,
            true,
            "Orbit",
            null,
            false,
            false,
            false,
            false,
            250,
            300,
            16000,
            health.Remaining.Fractions(defense)
        );
        var recharged = first with { Fractions = status.Remaining.Fractions(defense) };
        Assert.False(recharged.Changed(first));
        Assert.False((first with { Distance = 16100, Speed = 260 }).Changed(first));
        Assert.True((first with { Fractions = new(.44, .9, 1) }).Changed(first));
        Assert.True((first with { Move = "Evade" }).Changed(first));
        Assert.True((first with { Speed = 0 }).Changed(first));
    }

    [Theory]
    [InlineData(434, DogmaEffect.Microwarpdrive)]
    [InlineData(439, DogmaEffect.Afterburner)]
    public void PaidPropulsionChangesMotionWithoutStackingAndOnlyScramsSuppressMwd(int type, DogmaEffect effect)
    {
        using Fixture f = Prepare(type, effect);
        long drive = f.Fit(type);
        f.Fit((int)CombatWeaponType.CivilianGatlingRailgun);
        long tackleModule = f.Grant(3242);
        Space(f, effect);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var defense = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var origin = pilot.Position!;
        var target = new CapsuleerAttacker(
            Enemy,
            EnemyShip,
            601,
            origin + new SpacePosition(16_000, 0, 0),
            SpacePosition.Zero,
            30,
            40,
            f.Clock.Now,
            false,
            false
        );
        NavigationState navigation = new();
        var first = defense.Advance(pilot, navigation, null, f.Clock.Now, 1, [], proactive: target);
        var cycle = Assert.Single(first.State!.Cycles, value => value.ModuleId == drive);
        Assert.Equal(effect, cycle.Effect);
        var boosted = cycle.Propulsion!.Apply(pilot.Flight);
        Assert.True(boosted.MaxSpeed > pilot.Flight.MaxSpeed);
        Assert.Equal(boosted, first.Pilot.Flight);
        Assert.Equal(boosted.MaxSpeed * (1 - Math.Exp(-1 / boosted.InertiaTime)), navigation.Velocity.Length, 5);
        Assert.True(first.Pilot.Position!.DistanceTo(origin) > 0);
        var repeat = defense.Advance(first.Pilot, navigation, first.State, f.Clock.Now, 1, [], proactive: target);
        Assert.Equal(boosted, repeat.Pilot.Flight);
        Assert.Equal(first.Pilot.Position, repeat.Pilot.Position);

        void Tackle(bool scram)
        {
            using var tx = live.Economy.Begin(new(pilots: [Enemy], ships: [EnemyShip, pilot.ShipId]));
            var row =
                tx.Set<WorldTackle>().Find(tackleModule)
                ?? tx.Add(
                    new WorldTackle
                    {
                        ModuleId = tackleModule,
                        PilotId = Enemy,
                        SourceShipId = EnemyShip,
                        TargetId = pilot.ShipId,
                        SystemId = System,
                        TargetKind = TackleTargetKind.Ship,
                        StartedAt = f.Clock.Now,
                        ExpiresAt = cycle.ReadyAt,
                    }
                ).Entity;
            row.Effect = scram ? DogmaEffect.WarpScrambler : DogmaEffect.WarpDisruptor;
            row.TypeId = scram ? 447 : 3242;
            row.Strength = scram ? 2 : 1;
            row.MwdBlock = scram ? 1 : 0;
            tx.Commit();
        }
        Tackle(false);
        f.Clock.Milliseconds += 1000;
        var pointed = defense.Advance(repeat.Pilot, navigation, repeat.State, f.Clock.Now, 2, [], proactive: target);
        Assert.Equal(boosted, pointed.Pilot.Flight);
        Tackle(true);
        f.Clock.Milliseconds += 1000;
        var caught = defense.Advance(pointed.Pilot, navigation, pointed.State, f.Clock.Now, 3, [], proactive: target);
        Assert.Equal(effect == DogmaEffect.Microwarpdrive ? pilot.Flight : boosted, caught.Pilot.Flight);
        Assert.Equal(cycle.ReadyAt, Assert.Single(caught.State!.Cycles, value => value.ModuleId == drive).ReadyAt);
        var stopped = defense.Advance(caught.Pilot, navigation, caught.State, f.Clock.Now, 4, [], canFight: false);
        Assert.Equal(pilot.Flight, stopped.Pilot.Flight);
        using (var tx = live.Economy.Begin(new(pilots: [Enemy], ships: [EnemyShip, pilot.ShipId])))
        {
            tx.Remove(tx.Set<WorldTackle>().Find(tackleModule)!);
            tx.Commit();
        }
        f.Clock.Milliseconds += 15_000;
        var released = defense.Advance(stopped.Pilot, navigation, null, f.Clock.Now, 19, [], forceRetreat: true, proactive: target);
        Assert.False(released.WarpBlocked);
        Assert.True(released.Escape);
        Assert.Equal(pilot.Flight, released.Pilot.Flight);
        Assert.DoesNotContain(released.State!.Cycles, c => c.ModuleId == drive && c.Propulsion is not null);
    }

    // Supported module IDs from the committed build-3662168 fixture extracts.
    [Theory]
    [InlineData(399, DogmaEffect.ShieldBoosting, 0)]
    [InlineData(523, DogmaEffect.ArmorRepair, 0)]
    [InlineData(524, DogmaEffect.StructureRepair, 0)]
    [InlineData(2293, DogmaEffect.ActiveShieldResistance, 0)]
    [InlineData(11301, DogmaEffect.ActiveArmorResistance, 0)]
    [InlineData(439, DogmaEffect.Afterburner, 0)]
    [InlineData(434, DogmaEffect.Microwarpdrive, 0)]
    [InlineData(1973, DogmaEffect.SensorBooster, 0)]
    [InlineData(1977, DogmaEffect.TrackingComputer, 0)]
    [InlineData(35788, DogmaEffect.MissileGuidanceComputer, 0)]
    [InlineData(23533, DogmaEffect.OmnidirectionalTrackingLink, 0)]
    [InlineData(526, DogmaEffect.StasisWebifier, 0)]
    [InlineData(3242, DogmaEffect.WarpDisruptor, 0)]
    [InlineData(447, DogmaEffect.WarpScrambler, 0)]
    [InlineData(1955, DogmaEffect.PlayerEcm, 0)]
    [InlineData(1968, DogmaEffect.SensorDampener, 0)]
    [InlineData(2108, DogmaEffect.TrackingDisruptor, 0)]
    [InlineData(37543, DogmaEffect.GuidanceDisruptor, 0)]
    [InlineData(12709, DogmaEffect.TargetPainter, 0)]
    [InlineData(533, DogmaEffect.EnergyNeutralizer, 0)]
    [InlineData(530, DogmaEffect.EnergyNosferatu, 0)]
    [InlineData(3566, DogmaEffect.CapacitorBoosting, 3554)]
    [InlineData(32774, DogmaEffect.AncillaryShieldBoosting, 263)]
    [InlineData(33076, DogmaEffect.AncillaryArmorRepair, 28668)]
    [InlineData(499, DogmaEffect.UseMissiles, 212)]
    [InlineData(561, DogmaEffect.ProjectileFired, 215)]
    [InlineData(4409, DogmaEffect.SignatureSuppression, 0)]
    [InlineData(47254, DogmaEffect.AssaultDamageControl, 0)]
    public void DefenseUsesTheRealSupportedModuleAndCannotReplayItsPaidCycle(int type, DogmaEffect effect, int charge)
    {
        using Fixture f = Prepare(type, effect);
        long module = f.Fit(type);
        if (type != (int)CombatWeaponType.CivilianGatlingRailgun && effect != DogmaEffect.ProjectileFired)
        {
            f.Fit((int)CombatWeaponType.CivilianGatlingRailgun);
        }
        if (charge != 0)
        {
            long stack = f.Grant(charge, 100);
            f.Db.Services.GetRequiredService<IPilotAmmunition>().Load(f.PilotId, f.ShipId, [module], [stack], f.StationId, f.Clock.Now);
            f.Clock.Milliseconds += 60_000;
        }
        Space(f, effect);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var controller = f.Db.Services.GetRequiredService<CapsuleerDefense>();
        NavigationState navigation = new();
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var first = controller.Advance(pilot, navigation, null, f.Clock.Now, 1, []);
        Assert.NotNull(first.State);
        f.Clock.Milliseconds += 30_000;
        var second = controller.Advance(first.Pilot, navigation, first.State, f.Clock.Now, 31, []);
        var cycle =
            first.State!.Cycles.FirstOrDefault(cycle => cycle.ModuleId == module)
            ?? Assert.Single(second.State!.Cycles, cycle => cycle.ModuleId == module);
        Assert.Equal(effect, cycle.Effect);
        Assert.True(cycle.ReadyAt > cycle.StartedAt);
        var before = f.Db.Services.GetRequiredService<IPilotHealth>().Read(f.PilotId, f.Clock.Now);
        var duplicate = controller.Advance(second.Pilot, navigation, second.State, f.Clock.Now, 31, []);
        Assert.Equal(
            second.State!.Cycles.Where(value => value.ModuleId == module).Select(value => value.ReadyAt),
            duplicate.State!.Cycles.Where(value => value.ModuleId == module).Select(value => value.ReadyAt)
        );
        Assert.Equal(before.Remaining, f.Db.Services.GetRequiredService<IPilotHealth>().Read(f.PilotId, f.Clock.Now).Remaining);
    }

    internal static Fixture Prepare(int type, DogmaEffect effect, bool tackle = false, bool heat = false)
    {
        Fixture f = new();
        if (heat)
        {
            PassiveCatalogFixture.LoadOverload(f.CatalogPath);
        }
        int hull = 601;
        if (effect == DogmaEffect.SignatureSuppression)
        {
            PassiveCatalogFixture.LoadSignatureSuppression(f.CatalogPath);
            hull = 638;
        }
        if (effect == DogmaEffect.AssaultDamageControl)
        {
            PassiveCatalogFixture.LoadAssaultDamageControls(f.CatalogPath);
            hull = 11371;
        }
        if (hull != 601)
        {
            SmallHullTests.TrainCatalog(f);
            using WorldDbContext world = new(f.Db.Path);
            world.Ships.Find(f.ShipId)!.TypeId = hull;
            world.SaveChanges();
        }
        if (tackle || effect is DogmaEffect.StasisWebifier or DogmaEffect.WarpDisruptor or DogmaEffect.WarpScrambler)
        {
            PassiveCatalogFixture.LoadTackleTiers(f.CatalogPath);
        }
        if (
            effect
            is DogmaEffect.PlayerEcm
                or DogmaEffect.SensorDampener
                or DogmaEffect.TrackingDisruptor
                or DogmaEffect.GuidanceDisruptor
                or DogmaEffect.TargetPainter
        )
        {
            PassiveCatalogFixture.LoadPlayerEwar(f.CatalogPath);
        }
        if (effect is DogmaEffect.EnergyNeutralizer or DogmaEffect.EnergyNosferatu)
        {
            PassiveCatalogFixture.LoadCapacitorModules(f.CatalogPath);
        }
        if (effect is DogmaEffect.SensorBooster or DogmaEffect.TrackingComputer or DogmaEffect.MissileGuidanceComputer)
        {
            PassiveCatalogFixture.LoadSupportTiers(f.CatalogPath);
        }
        if (effect == DogmaEffect.OmnidirectionalTrackingLink)
        {
            PassiveCatalogFixture.LoadDroneEquipment(f.CatalogPath);
        }
        if (effect is DogmaEffect.AncillaryShieldBoosting or DogmaEffect.AncillaryArmorRepair)
        {
            PassiveCatalogFixture.LoadAncillaryRepairs(f.CatalogPath);
        }
        if (effect == DogmaEffect.StructureRepair)
        {
            PassiveCatalogFixture.LoadHullRepairTiers(f.CatalogPath);
        }
        if (effect == DogmaEffect.UseMissiles)
        {
            PassiveCatalogFixture.LoadMissileTiers(f.CatalogPath);
        }
        if (effect == DogmaEffect.ProjectileFired)
        {
            PassiveCatalogFixture.LoadWeaponTiers(f.CatalogPath);
        }
        using CatalogDbContext catalog = new(f.CatalogPath, writable: true);
        string security = "{\"securityStatus\":0}";
        catalog.Database.ExecuteSql($"INSERT OR REPLACE INTO SourceRecord VALUES ('client/systems','30000142',{security})");
        foreach (
            var attribute in new[]
            {
                DogmaAttributeId.HighSlots,
                DogmaAttributeId.MediumSlots,
                DogmaAttributeId.LowSlots,
                DogmaAttributeId.CpuOutput,
                DogmaAttributeId.PowerOutput,
                DogmaAttributeId.CapacitorCapacity,
            }
        )
        {
            double value = attribute is DogmaAttributeId.HighSlots or DogmaAttributeId.MediumSlots or DogmaAttributeId.LowSlots
                ? 8
                : 1_000_000;
            catalog.Database.ExecuteSql($"INSERT OR REPLACE INTO TypeAttribute VALUES ({hull},{(int)attribute},{value})");
        }
        return f;
    }

    internal static void Space(Fixture f, DogmaEffect effect)
    {
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var position = new SpacePosition(pilot.X + pilot.Flight.StationRadius + 50_000, pilot.Y, pilot.Z);
        f.Db.Store.SetPosition(f.ShipId, position, System);
        f.Db.Store.SetPosition(EnemyShip, position + new SpacePosition(500, 0, 0), System);
        var health = f.Db.Services.GetRequiredService<IPilotHealth>().Read(f.PilotId, f.Clock.Now);
        using (WorldDbContext world = new(f.Db.Path))
        {
            var state = world.Set<ShipHealthState>().Find(f.ShipId) ?? world.Add(new ShipHealthState { ShipId = f.ShipId }).Entity;
            state.ShieldCharge = health.Defense.Shield * .25;
            state.ArmorDamage = health.Defense.Armor * (effect == DogmaEffect.AssaultDamageControl ? .65 : .3);
            state.StructureDamage = effect == DogmaEffect.StructureRepair ? health.Defense.Structure * .21 : 0;
            state.UpdatedAt = f.Clock.Now;
            var sourceEnergy = world.Set<ShipEnergy>().Find(f.ShipId) ?? world.Add(new ShipEnergy { ShipId = f.ShipId }).Entity;
            sourceEnergy.Charge = effect is DogmaEffect.CapacitorBoosting or DogmaEffect.EnergyNosferatu ? 250_000 : 900_000;
            sourceEnergy.UpdatedAt = f.Clock.Now;
            world.Add(
                new ShipEnergy
                {
                    ShipId = EnemyShip,
                    Charge = 1_000_000,
                    UpdatedAt = f.Clock.Now,
                }
            );
            world.Add(
                new SavedPilotHostility
                {
                    SourceShipId = EnemyShip,
                    TargetShipId = f.ShipId,
                    LastAttackAt = f.Clock.Now,
                    ExpiresAt = f.Clock.Now + TimeSpan.FromMinutes(15).Ticks,
                }
            );
            world.SaveChanges();
        }
        var space = f.Db.Services.GetRequiredService<SharedSpace>();
        foreach (long account in new long[] { 1000001, 1000002 })
        {
            var contact = f.Db.Store.FindPilot(account)!;
            space.Publish(new(PilotContact.From(contact), SpacePosition.Zero, null, 0, null));
        }
    }
}
