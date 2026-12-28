using Eden.Data.World.Agents;
using Eden.Data.World.Combat.Npcs;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Mining;
using Eden.Infrastructure.Operations;
using Eden.Protocol.Agents;
using Eden.Protocol.Combat;
using Eden.Protocol.Exploration;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Skills;
using Eden.Protocol.Tests.Fixtures;
using Eden.Protocol.Tests.PilotSessions;
using Eden.Server;
using Eden.World.Catalog;
using Eden.World.Combat.Npcs;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed class EnforcerCareerTests
{
    private const long Enforcer = 3018935;
    private const int EnforcerStation = 60015027;
    private const long Pilot = MissionFixture.PilotId;
    private const int Civilians = 24441;

    [Fact]
    public void GateAlarmBetweenSimulationFramesRechecksPosition()
    {
        using var fixture = Create(3164, agent: 3018921, station: 60015021, combatScene: true);
        var offer = fixture.Accept(fixture.Request(3018921));
        var gate = Assert.IsType<MissionVisitPoint>(Assert.Single(fixture.Missions.Sites(offer.SystemId)).CareerVisit);
        var scene = fixture.Handler<CombatAnomalyHandler>();
        var context = fixture.Context;
        fixture.Relocate(offer.SystemId, gate.Position + new SpacePosition(gate.Radius + 300, 0, 0));
        scene.Advance(context);
        Assert.Equal(fixture.Clock.Now + TimeSpan.TicksPerSecond / 2, scene.NextGateAlarm);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromMilliseconds(500));
        Assert.IsType<SmugglerGateAlarm>(scene.PollGateAlarm(context));
        Assert.Null(scene.PollGateAlarm(context));
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromMilliseconds(500));
        Assert.Null(scene.PollGateAlarm(context));
        Assert.Null(scene.NextGateAlarm);
    }

    [Theory]
    [InlineData(3018921, 60015021, 3164)]
    [InlineData(3018920, 60015037, 3162)]
    [InlineData(3018935, 60015027, 3163)]
    [InlineData(3018923, 60015029, 3165)]
    public void SmugglerGatePulsesAfterVisit(long agent, int station, int previous)
    {
        using var fixture = Create(previous, agent: agent, station: station, combatScene: true);
        var offer = fixture.Accept(fixture.Request(agent));
        var site = Assert.Single(fixture.Missions.Sites(offer.SystemId));
        var gate = Assert.IsType<MissionVisitPoint>(site.CareerVisit);
        var context = fixture.Context;
        var scene = fixture.Handler<CombatAnomalyHandler>();
        var monitor = fixture.Handler<PilotDamageMonitor>();
        List<PilotDamage> hits = [];
        Assert.IsType<PilotDamageSignal>(fixture.Services.GetRequiredService<IPilotDamageEvents>()).Applied += hits.Add;
        void Tick(int milliseconds)
        {
            fixture.Clock.AdvanceWallTime(TimeSpan.FromMilliseconds(milliseconds));
            scene.Advance(context);
            monitor.Advance(context);
        }
        fixture.Relocate(offer.SystemId, offer.Position);
        monitor.Enter(context);
        Tick(0);
        Assert.Empty(hits);
        fixture.Relocate(offer.SystemId, gate.Position + new SpacePosition(gate.Radius + 300, 0, 0));
        Assert.False(fixture.Missions.VisitCareerSite(Pilot + 1, offer.SystemId, offer.Id));
        Tick(0);
        Assert.True(fixture.Missions.Current(Pilot, agent)!.ObjectiveComplete);
        void AssertBursts(int count, int alarmCount)
        {
            Assert.Equal(6 * count, hits.Count);
            var messages = context.NotificationsBeforeFlight.OfType<DamageMessageNotification>().ToArray();
            Assert.Equal(hits.Count, messages.Length);
            for (int i = 0; i < hits.Count; i++)
            {
                var hit = hits[i];
                Assert.Equal(gate.ObjectId, hit.AttackerShipId);
                Assert.InRange(hit.Damage.Thermal * 0.8, 8, 15);
                Assert.True(hit.Applied > 0);
                if (i % 6 != 0)
                {
                    var previousHealth = hits[i - 1].Health.Remaining;
                    var health = hit.Health.Remaining;
                    double lost =
                        previousHealth.Shield
                        + previousHealth.Armor
                        + previousHealth.Structure
                        - health.Shield
                        - health.Armor
                        - health.Structure;
                    Assert.Equal(hit.Applied, lost, 6);
                }
                var message = messages[i].Message.ToBlue();
                Assert.Equal(gate.ObjectId, message["source"]);
                Assert.Equal(hit.Applied, message["damage"]);
                Assert.False(message.ContainsKey("weapon"));
            }
            var sounds = context.Notifications.Where(n => n.Name == "OnDungeonTriggerAudio").ToArray();
            Assert.Equal(alarmCount, sounds.Length);
            foreach (var sound in sounds)
            {
                var args = Assert.IsType<object?[]>(BlueMarshal.Decode(BlueMarshal.Encode(sound.Arguments)));
                Assert.Equal(2051L, args[0]);
                Assert.Equal("dungeon_trigger_uiwarning01_play", BlueMarshal.Text(args[1]));
            }
        }
        AssertBursts(1, 1);
        Tick(0);
        Tick(499);
        AssertBursts(1, 1);
        Tick(1);
        AssertBursts(1, 2);
        for (int i = 2; i < 20; i++)
        {
            Tick(500);
        }
        AssertBursts(1, 20);
        Tick(500);
        AssertBursts(2, 21);
        Tick(1700);
        AssertBursts(2, 22);
        fixture.Relocate(offer.SystemId, offer.Position);
        Tick(500);
        Tick(10000);
        AssertBursts(2, 22);
    }

    [Theory]
    [InlineData(3018921, 60015021, 3164, 3129)]
    [InlineData(3018920, 60015037, 3162, 3128)]
    [InlineData(3018935, 60015027, 3163, 3131)]
    [InlineData(3018923, 60015029, 3165, 3130)]
    public void SmugglerGateTracksLiveApproach(long agent, int station, int previous, int mission) =>
        AssertLiveApproach(agent, station, previous, mission, 24252);

    [Theory]
    [InlineData(3018921, 60015021, 3142, 3146)]
    [InlineData(3018920, 60015037, 3140, 3145)]
    [InlineData(3018935, 60015027, 3143, 3147)]
    [InlineData(3018923, 60015029, 3144, 3148)]
    public void EnforcerHotelTracksLiveApproach(long agent, int station, int previous, int mission) =>
        AssertLiveApproach(agent, station, previous, mission, 64184);

    private static void AssertLiveApproach(long agent, int station, int previous, int mission, int targetType)
    {
        using var fixture = Create(previous, agent: agent, station: station, combatScene: true);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(mission, offer.MissionId);
        var tracker = fixture.Handler<MissionTrackerHandler>();
        string[] Current() =>
            Assert
                .IsType<List<object?>>(MissionFixture.Reply(fixture.Call("missionTrackerMgr", "GetMissionInfoItems", [agent])))
                .Select(value => BlueMarshal.Text(value!))
                .ToArray();
        Assert.Equal("TravelTo", Current()[0]);
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var site = Assert.Single(fixture.Missions.Sites(offer.SystemId));
        var visit = Assert.IsType<MissionVisitPoint>(site.CareerVisit);
        var target = Assert.Single(site.Objects, body => body.Id == visit.ObjectId);
        Assert.Equal(targetType, target.TypeId);
        string[] expected = ["Approach", $"{target.TypeId}", $"{target.Id}"];
        Assert.Equal(expected, Current());
        fixture.Context.Notifications.Clear();
        tracker.Advance(fixture.Context);
        var update = Assert.Single(fixture.Context.Notifications.OfType<MissionsUpdated>());
        var args = Assert.IsType<object?[]>(BlueMarshal.Decode(BlueMarshal.Encode(update.Arguments)));
        var fields = BlueRead.Fields(Assert.Single(Assert.IsType<List<object?>>(args[0])));
        Assert.Equal(expected, Assert.IsType<List<object?>>(fields["info"]).Select(value => BlueMarshal.Text(value!)));
        Assert.False(fixture.Missions.VisitCareerSite(Pilot, offer.SystemId, offer.Id));
        Move(fixture, offer.SystemId, visit.Position);
        Assert.True(fixture.Missions.VisitCareerSite(Pilot, offer.SystemId, offer.Id));
        Assert.Equal("AllObjectivesComplete", Current()[0]);
    }

    [Theory]
    [InlineData(3018921, 60015021, 3142, 3146)]
    [InlineData(3018920, 60015037, 3140, 3145)]
    [InlineData(3018935, 60015027, 3143, 3147)]
    [InlineData(3018923, 60015029, 3144, 3148)]
    public void HotelExplodesOnceOnVisitButNotWhenLeavingGrid(long agent, int station, int previous, int mission)
    {
        using var fixture = Create(previous, agent: agent, station: station, combatScene: true);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(mission, offer.MissionId);
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var site = Assert.Single(fixture.Missions.Sites(offer.SystemId));
        var visit = Assert.IsType<MissionVisitPoint>(site.CareerVisit);
        var hotel = Assert.Single(site.Objects, o => o.Id == visit.ObjectId);
        Assert.Equal(64184, hotel.TypeId);
        var ctx = fixture.Context;
        var scene = fixture.Handler<CombatAnomalyHandler>();
        var monitor = fixture.Handler<PilotDamageMonitor>();
        var flight = ctx.Flight;
        monitor.Enter(ctx);
        scene.Advance(ctx);
        flight.Updates.Clear();
        flight.RefreshAnomalies([]);
        Assert.DoesNotContain(flight.Updates, u => u.Command is DestinyCommand.TerminalPlayDestructionEffect);
        Assert.Contains(flight.Updates, u => u.Command is DestinyCommand.RemoveBall { Explode: false } r && r.Id == hotel.Id);
        Assert.Empty(Wave(fixture, offer.Id, 0));

        fixture.Relocate(offer.SystemId, visit.Position);
        flight.RefreshAnomalies(site.Objects);
        flight.Updates.Clear();
        scene.Advance(ctx);
        monitor.Advance(ctx);
        scene.Advance(ctx);
        monitor.Advance(ctx);
        var commands = flight.Updates.Select(u => u.Command).ToList();
        var effect = Assert.Single(commands.OfType<DestinyCommand.TerminalPlayDestructionEffect>());
        var removal = Assert.Single(commands.OfType<DestinyCommand.RemoveBall>(), r => r.Id == hotel.Id);
        Assert.False(removal.Explode);
        Assert.Equal(hotel.Id, effect.Id);
        Assert.Equal(commands.IndexOf(effect) + 1, commands.IndexOf(removal));
        var wire = BlueRead.Tuple(BlueMarshal.Decode(BlueMarshal.Encode(effect)), 2);
        Assert.Equal("TerminalPlayDestructionEffect", BlueRead.Text(wire[0]));
        Assert.Equal(new object?[] { hotel.Id, null }, BlueRead.Tuple(wire[1], 2));
        var hit = Assert.Single(ctx.NotificationsBeforeFlight.OfType<DamageMessageNotification>()).Message.ToBlue();
        Assert.Equal(hotel.Id, hit["source"]);
        Assert.True(BlueRead.Number(hit["damage"]) > 0);
        Assert.True(fixture.Missions.Current(Pilot, agent)!.ObjectiveComplete);
        Assert.Equal(3, Wave(fixture, offer.Id, 0).Length);
    }

    [Fact]
    public void CashFlowKeepsHostilesVisibleBetweenWaves()
    {
        const int agent = 3018921;
        const int station = 60015021;
        using MissionFixture fixture = new(
            live: true,
            combatScene: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        fixture.Dock(station);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(3121, offer.MissionId);
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var flight = fixture.Context.Flight;
        flight.RefreshNpcs();
        var first = Assert.Single(Wave(fixture, offer.Id, 0));
        Assert.Equal(16936, Assert.Single(flight.VisibleNpcs, n => n.Id == first).TypeId);
        HashSet<long> seen = [first];
        HashSet<long> destroyed = [];

        void Kill(long id, int remaining, int total, bool directHit = true)
        {
            var npc = Assert.Single(flight.VisibleNpcs, n => n.Id == id);
            flight.Updates.Clear();
            fixture.Kill(id);
            if (directHit)
            {
                flight.NotifyHealth(npc.Health with { Remaining = new(0, 0, 0) });
            }
            flight.RefreshNpcs();
            // Michelle sends DoBallRemove synchronously. ScatterEvent observers can run after the whole batch.
            var batch = new DestinyUpdatesNotification(flight.Updates);
            var updates = Assert.IsType<List<object?>>(BlueMarshal.Decode(BlueMarshal.Encode(batch.Arguments[0])));
            List<(long Id, bool Added)> deferred = [];
            HashSet<long> explosions = [];
            bool removed = false;
            foreach (var update in updates)
            {
                var command = Assert.IsType<object?[]>(Assert.IsType<object?[]>(update)[1]);
                var args = Assert.IsType<object?[]>(command[1]);
                switch (BlueMarshal.Text(command[0]))
                {
                    case "AddBalls":
                        var chunk = Assert.IsType<object?[]>(Assert.Single(args));
                        foreach (var item in Assert.IsType<List<object?>>(chunk[1]))
                        {
                            var fields = BlueRead.Fields(Assert.IsType<BlueInstance>(item).State);
                            Assert.Equal(16936L, fields["typeID"]);
                            Assert.True(Assert.IsType<double>(fields["hostile_response_threshold"]) > 0);
                            deferred.Add((Assert.IsType<long>(fields["itemID"]), true));
                        }
                        break;
                    case "OnDamageStateChange" when args[0] is long target && target == id:
                        Assert.Equal(0d, Assert.IsType<object?[]>(args[1])[2]);
                        deferred.Add((id, false));
                        break;
                    case "RemoveBall":
                        Assert.Equal(id, args[0]);
                        destroyed.Add(id);
                        removed = true;
                        Assert.True(remaining == 0 || seen.Count > destroyed.Count, "DoBallRemove completed the goal before OnBallAdded");
                        break;
                    case "TerminalPlayDestructionEffect":
                        Assert.Equal(new object?[] { id, null }, args);
                        explosions.Add(id);
                        break;
                    case "RemoveBalls":
                        var ids = Assert.IsType<List<object?>>(Assert.Single(args));
                        Assert.Equal(id, Assert.Single(ids));
                        Assert.True(explosions.Remove(id));
                        deferred.Add((id, false));
                        removed = true;
                        break;
                }
            }
            Assert.True(removed);
            Assert.Empty(explosions);
            foreach (var change in deferred)
            {
                if (change.Added)
                {
                    Assert.True(seen.Add(change.Id));
                }
                else
                {
                    destroyed.Add(change.Id);
                }
                Assert.True(remaining == 0 || seen.Count > destroyed.Count);
            }
            Assert.Equal((remaining, total), (seen.Count - destroyed.Count, seen.Count));
            Assert.DoesNotContain(flight.VisibleNpcs, n => n.Id == id);
        }

        Kill(first, 2, 3);
        var pair = Wave(fixture, offer.Id, 1);
        Kill(pair[0], 1, 3);
        Kill(pair[1], 1, 4, directHit: false);
        Kill(Assert.Single(Wave(fixture, offer.Id, 2)), 0, 4);
        Assert.True(fixture.Missions.Current(Pilot, agent)!.ObjectiveComplete);
    }

    [Fact]
    public void EnforcerRescueTransfersCargoOnlyOnCommittedFinalKill()
    {
        using var fixture = Create(previous: 3122);
        var offer = fixture.Accept(fixture.Request(Enforcer));
        Assert.Equal(3160, offer.MissionId);
        Move(fixture, offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var initial = Wave(fixture, offer.Id, 0);
        Assert.Equal(3, initial.Length);
        foreach (long id in initial)
        {
            fixture.Kill(id);
        }
        var final = Wave(fixture, offer.Id, 1);
        Assert.Equal(2, final.Length);
        fixture.Kill(final[0]);
        fixture.Kill(final[1], commit: false);
        Assert.Empty(Items(fixture, Civilians));
        Assert.False(fixture.Missions.Current(Pilot, Enforcer)!.ObjectiveComplete);

        fixture.Kill(final[1]);
        var cargo = Assert.Single(Items(fixture, Civilians));
        Assert.Equal(fixture.Context.Pilot.ShipId, cargo.LocationId);
        Assert.Equal((int)InventoryFlag.Cargo, cargo.FlagId);
        Assert.Equal(1, cargo.Quantity);
        Assert.True(fixture.Missions.Current(Pilot, Enforcer)!.ObjectiveComplete);
    }

    [Fact]
    public async Task EnforcerHotelRequiresOwnerProximityAndKeepsAmbushAcrossCheckpoint()
    {
        using var fixture = Create(previous: 3143);
        List<PilotDamage> damage = [];
        var signal = Assert.IsType<PilotDamageSignal>(fixture.Services.GetRequiredService<IPilotDamageEvents>());
        signal.Applied += damage.Add;
        var offer = fixture.Accept(fixture.Request(Enforcer));
        Assert.Equal(3147, offer.MissionId);
        var site = Assert.Single(fixture.Missions.Sites(offer.SystemId));
        var visit = Assert.IsType<MissionVisitPoint>(site.CareerVisit);
        Assert.Contains(site.Objects, body => body.Id == visit.ObjectId && body.Name == "Hotel Kim");

        Move(fixture, offer.SystemId, site.Position);
        Assert.False(fixture.Missions.VisitCareerSite(Pilot, offer.SystemId, offer.Id));
        Assert.Empty(Wave(fixture, offer.Id, 0));
        Move(fixture, offer.SystemId, visit.Position + new SpacePosition(visit.Radius + 500, 0, 0));
        Assert.False(fixture.Missions.VisitCareerSite(Pilot + 1, offer.SystemId, offer.Id));
        Assert.Empty(damage);
        Assert.True(fixture.Missions.VisitCareerSite(Pilot, offer.SystemId, offer.Id));
        Assert.False(fixture.Missions.VisitCareerSite(Pilot, offer.SystemId, offer.Id));
        var hit = Assert.Single(damage);
        Assert.Equal(250, hit.Damage.Thermal);
        Assert.Equal(visit.ObjectId, hit.AttackerShipId);
        Assert.Equal(3, Wave(fixture, offer.Id, 0).Length);
        Assert.DoesNotContain(Assert.Single(fixture.Missions.Sites(offer.SystemId)).Objects, body => body.Id == visit.ObjectId);

        await LiveWorld.Find(fixture.Db.Path)!.FlushAsync();
        fixture.StopResident();
        using var reopened = ServerServices.Build(new(fixture.Db.Path), fixture.Clock, liveWorld: true);
        var missions = reopened.GetRequiredService<IPilotMissions>();
        Assert.True(missions.Current(Pilot, Enforcer)!.ObjectiveComplete);
        Assert.False(missions.VisitCareerSite(Pilot, offer.SystemId, offer.Id));
        Assert.Equal(3, Wave(fixture, offer.Id, 0).Length);
        Assert.DoesNotContain(Assert.Single(missions.Sites(offer.SystemId)).Objects, body => body.Id == visit.ObjectId);
    }

    [Fact]
    public void NonfatalTurretDamageSpawnsTheEnforcerWarehouseReinforcementOnce()
    {
        using var fixture = Create(
            previous: 3134,
            configure: catalog =>
                catalog.Database.ExecuteSqlRaw(
                    """
                    INSERT OR IGNORE INTO DogmaAttribute(Id,Name) VALUES (6,'capacitorNeed'),(14,'hiSlots'),(48,'cpuOutput'),
                        (11,'powerOutput'),(76,'maxTargetRange');
                    INSERT OR REPLACE INTO TypeAttribute VALUES (601,14,2),(601,48,125),(601,11,23),(601,76,50000),
                        (3638,6,0),(3638,51,1000),(3638,54,10000),(3638,64,1),(3638,117,20),
                        (3638,158,3000),(3638,160,500),(3638,620,40);
                    """
                )
        );
        fixture.Dock(MissionFixture.StationId);
        var gun = Assert.Single(
            fixture.Services.GetRequiredService<IPilotInventory>().List(Pilot, MissionFixture.StationId),
            item => item.TypeId == (int)CombatWeaponType.CivilianGatlingRailgun
        );
        var fitting = fixture.Services.GetRequiredService<IPilotFitting>();
        fitting.Fit(Pilot, [gun.Id], MissionFixture.StationId, (int)InventoryFlag.AutoFit);
        fitting.SetOnline(Pilot, fixture.Context.Pilot.ShipId, gun.Id, true);
        fixture.Dock(EnforcerStation);

        var offer = fixture.Accept(fixture.Request(Enforcer));
        Assert.Equal(3139, offer.MissionId);
        var live = fixture.Services.GetRequiredService<LiveWorld>();
        var warehouse = live.Economy.Inspect(world =>
            Assert.Single(world.Filter<SavedMissionStructure>(structure => structure.MissionId == offer.Id)).NpcId
        );
        var encounters = fixture.Services.GetRequiredService<INpcEncounters>();
        var target = Assert.Single(encounters.List(offer.SystemId, fixture.Clock.Now), contact => contact.Id == warehouse);
        Move(fixture, offer.SystemId, target.Position + new SpacePosition(target.Radius + 1000, 0, 0));
        var combat = fixture.Services.GetRequiredService<IPilotCombat>();
        Assert.Empty(Wave(fixture, offer.Id, 3));

        CheckHit();
        long[] reinforcement = Wave(fixture, offer.Id, 3);
        Assert.Equal(4, reinforcement.Length);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(2));
        CheckHit();
        Assert.Equal(reinforcement, Wave(fixture, offer.Id, 3));
        Assert.False(fixture.Missions.Current(Pilot, Enforcer)!.ObjectiveComplete);

        void CheckHit()
        {
            var hit = combat.Fire(Pilot, gun.Id, target.Id, SpacePosition.Zero, fixture.Clock.Now, 0.05, WeaponActivation.Laser);
            Assert.True(hit.Applied > 0);
            Assert.False(hit.Destroyed);
        }
    }

    [Theory]
    [InlineData(3018920, 60015037, 13866, 3149, 64149)]
    [InlineData(3018921, 60015021, 13867, 3150, 64141)]
    [InlineData(3018935, 60015027, 13868, 3151, 64153)]
    [InlineData(3018923, 60015029, 13869, 3152, 64145)]
    public void CashFlowFinaleGuidesEachPocket(long agent, int station, int previous, int mission, int towerType)
    {
        using var fixture = Create(previous, agent: agent, station: station, combatScene: true);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(mission, offer.MissionId);
        string[] Current() =>
            Assert
                .IsType<List<object?>>(MissionFixture.Reply(fixture.Call("missionTrackerMgr", "GetMissionInfoItems", [agent])))
                .Select(value => BlueMarshal.Text(value!))
                .ToArray();
        Assert.Equal("TravelTo", Current()[0]);
        var sites = fixture.Missions.Sites(offer.SystemId);
        var position = offer.Position;
        int wave = 0;
        foreach (int count in new[] { 0, 2, 3 })
        {
            fixture.Relocate(offer.SystemId, position);
            fixture.Missions.Arrive(offer.SystemId, position);
            var gate = Assert.Single(sites.Single(site => site.Position == position).Gates);
            string[] expected = ["GoToGate", $"{gate.Id}"];
            Assert.Equal(expected, Current());
            for (int i = 0; i < count; i++)
            {
                var enemies = Wave(fixture, offer.Id, wave++);
                Assert.NotEmpty(enemies);
                foreach (long enemy in enemies)
                {
                    fixture.Kill(enemy);
                }
                Assert.Equal(expected, Current());
            }
            position = gate.Destination;
        }
        fixture.Relocate(offer.SystemId, position);
        fixture.Missions.Arrive(offer.SystemId, position);
        Assert.Equal("DestroyAll", Assert.Single(Current()));
        var encounters = fixture.Services.GetRequiredService<INpcEncounters>();
        fixture.Clock.AdvanceWallTime(TimeSpan.FromMinutes(1));
        var tower = Assert.Single(encounters.List(offer.SystemId, fixture.Clock.Now), n => n.TypeId == towerType);
        Assert.Equal(0, tower.Health.Defense.Shield);
        Assert.Equal(0, tower.Health.Remaining.Shield);
        Assert.True(tower.Health.Remaining.Armor > 0);
        Assert.Empty(Wave(fixture, offer.Id, 6));
        fixture.Kill(tower.Id);
        long capsule = Assert.Single(Wave(fixture, offer.Id, 6));
        Assert.Equal("DestroyAll", Assert.Single(Current()));
        var live = LiveWorld.Find(fixture.Db.Path)!;
        long ship = fixture.Context.Pilot.ShipId;
        using (var action = live.Economy.Begin(new(pilots: [Pilot], resources: [new(SharedSimulationResource.Npc, capsule)])))
        using (var catalog = new CatalogDbContext(new WorldDatabase(fixture.Db.Path).CatalogPath))
        {
            var npc = action.Set<WorldNpc>().Find(capsule)!;
            var hit = NpcDamagePersistence.Apply(
                action,
                catalog,
                npc,
                action.Pilots.Single(p => p.Id == Pilot),
                ship,
                new NpcProfileCatalog().Read(catalog, npc.TypeId).Attributes,
                new DamageVector(10, 0, 0, 0),
                fixture.Clock.Now
            );
            Assert.True(hit.Applied > 0);
            Assert.False(hit.Destroyed);
            action.Commit();
        }
        var combat = fixture.Services.GetRequiredService<INpcCombat>();
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(1));
        Assert.Null(combat.Fire(Pilot, ship, capsule, SpacePosition.Zero, fixture.Clock.Now, 0.5, 1));
        var pod = Assert.Single(encounters.List(offer.SystemId, fixture.Clock.Now), n => n.Id == capsule);
        Assert.Null(pod.Navigation);
        combat.Disengage(ship, capsule);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(1));
        var after = Assert.Single(encounters.List(offer.SystemId, fixture.Clock.Now), n => n.Id == capsule);
        Assert.Null(after.Navigation);
        Assert.Equal(pod.Position, after.Position);
        Assert.False(fixture.Missions.Current(Pilot, agent)!.ObjectiveComplete);
        fixture.Kill(capsule);
        Assert.Equal("AllObjectivesComplete", Current()[0]);
    }

    [Fact]
    public async Task CashFlowGuardsReachClientBeforeWarpEnds()
    {
        const long agent = 3018921;
        const long account = 1000001;
        const long client = 42;
        using var f = Create(13867, agent: agent, station: 60015021, combatScene: true);
        var offer = f.Accept(f.Request(agent));
        var context = f.Context;
        var rooms = f.Missions.Sites(offer.SystemId);
        var lobbyGate = Assert.Single(rooms.Single(site => site.Position == offer.Position).Gates);
        var next = Assert.Single(rooms.Single(site => site.Position == lobbyGate.Destination).Gates);
        var updates = f.Handler<PilotUpdateCoordinator>();
        var skills = f.Handler<SkillHandler>();
        var ticks = new PilotSessionTick(
            f.Clock,
            updates,
            skills,
            f.Services.GetRequiredService<IAsteroidField>(),
            f.Services.GetRequiredService<IPilotOperationScope>(),
            anomalies: f.Handler<CombatAnomalyHandler>()
        );
        List<IncomingMachoPacket> packets = [];
        PilotSessionOutput output = new(
            context,
            account,
            client,
            packet =>
            {
                packets.Add(IncomingMachoPacket.Read(BlueMarshal.Decode(BlueMarshal.Encode(packet))));
                return Task.CompletedTask;
            },
            _ => { }
        );
        var calls = new PilotSessionCalls(
            context,
            output,
            f.Handler<PilotCallRouter>(),
            updates,
            skills,
            f.Clock,
            _ => { },
            account,
            client
        );

        await Enter(lobbyGate, next, 0, 6);
        Assert.Throws<InvalidDataException>(() => f.Missions.Gate(Pilot, next.Id));
        for (int wave = 0; wave < 2; wave++)
        {
            foreach (long id in Wave(f, offer.Id, wave))
            {
                f.Kill(id);
            }
        }
        var last = Assert.Single(rooms.Single(site => site.Position == next.Destination).Gates);
        await Enter(next, last, 2, 4);

        async Task Enter(MissionGate from, MissionGate destination, int wave, int count)
        {
            f.Relocate(offer.SystemId, from.Position);
            await ticks.AdvanceAsync(context, output, _ => { }, account, client);
            packets.Clear();
            await calls.ProcessAsync(PilotServicesTests.Request("keeper", "ActivateAccelerationGate", [from.Id]));
            await FinishWarp();
            var guards = Wave(f, offer.Id, wave);
            Assert.Equal(count, guards.Length);
            foreach (long id in guards)
            {
                var trace = Trace(destination.Id, id);
                Assert.True(trace.Objective >= 0 && trace.Objective < trace.WarpEnd, $"Gate packets: {trace}");
                Assert.True(trace.Contact >= 0 && trace.Contact < trace.WarpEnd, $"Guardian packets: {trace}");
            }
        }

        async Task FinishWarp()
        {
            Assert.Single(packets, packet => packet.Name.EndsWith(".CallRsp", StringComparison.Ordinal));
            bool enteredWarp = false;
            for (int step = 0; step < 90; step++)
            {
                f.Clock.Seconds++;
                await ticks.AdvanceAsync(context, output, _ => { }, account, client);
                if (enteredWarp && !context.Flight.InWarp)
                {
                    return;
                }
                enteredWarp |= context.Flight.InWarp;
            }
            Assert.Fail("The ship did not finish its warp.");
        }

        (int Objective, int Contact, int WarpEnd) Trace(long gateId, long contactId)
        {
            string[] objective = ["GoToGate", FormattableString.Invariant($"{gateId}")];
            int goal = packets.FindIndex(packet =>
                EventName(packet) == "OnMissionsUpdated"
                && Assert
                    .IsType<List<object?>>(Arguments(packet)[0])
                    .Select(BlueRead.Fields)
                    .Any(row =>
                        Equals(row["agentID"], agent)
                        && row["info"] is List<object?> info
                        && info.Select(BlueRead.Text).SequenceEqual(objective)
                    )
            );
            int contact = packets.FindIndex(packet =>
                Commands(packet)
                    .Any(command =>
                        BlueRead.Text(command[0]) == "AddBalls"
                        && Assert
                            .IsType<List<object?>>(BlueRead.Tuple(BlueRead.Tuple(command[1], 1)[0], 3)[1])
                            .OfType<BlueInstance>()
                            .Any(slim => Equals(BlueRead.Fields(slim.State)["itemID"], contactId))
                    )
            );
            int end = packets.FindIndex(packet =>
                Commands(packet)
                    .Any(command =>
                        BlueRead.Text(command[0]) == "OnSpecialFX"
                        && BlueRead.Tuple(command[1], 9) is [long shipId, _, _, _, _, var effect, _, false, _]
                        && shipId == context.Pilot.ShipId
                        && BlueRead.Text(effect) == "effects.Warping"
                    )
            );
            Assert.True(end >= 0, "The warp effect never ended.");
            Assert.Equal(objective, CurrentObjective().Select(BlueRead.Text));
            return (goal, contact, end);
        }

        static string? EventName(IncomingMachoPacket packet) =>
            packet.Name == PilotSessionWire.PacketNamespace + "Notification" ? BlueRead.Text(packet.Destination()[1]) : null;

        static object?[] Arguments(IncomingMachoPacket packet) =>
            Assert.IsType<object?[]>(BlueRead.Tuple(BlueRead.Tuple(BlueMarshal.Decode(packet.CallBytes()), 2)[1], 2)[1]);

        static IEnumerable<object?[]> Commands(IncomingMachoPacket packet) =>
            EventName(packet) == "DoDestinyUpdate"
                ? Assert.IsType<List<object?>>(Arguments(packet)[0]).Select(update => BlueRead.Tuple(BlueRead.Tuple(update, 2)[1], 2))
                : [];

        List<object?> CurrentObjective() =>
            Assert.IsType<List<object?>>(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [agent])));
    }

    [Fact]
    public void EnforcerTowerDestructionReleasesTheRequiredPirateCapsule()
    {
        using var fixture = Create(previous: 13868);
        var offer = fixture.Accept(fixture.Request(Enforcer));
        Assert.Equal(3151, offer.MissionId);
        var sites = fixture.Missions.Sites(offer.SystemId);
        Assert.Equal(4, sites.Count);
        Assert.Equal(2, sites.SelectMany(site => site.Gates).Count(gate => gate.RequiresClear));
        var final = sites.Single(site => site.Gates.Count == 0);
        fixture.Missions.Arrive(offer.SystemId, final.Position);
        var guards = Wave(fixture, offer.Id, 5);
        Assert.Equal(3, guards.Length);
        foreach (long guard in guards)
        {
            fixture.Kill(guard);
        }
        Assert.Empty(Wave(fixture, offer.Id, 6));
        Assert.False(fixture.Missions.Current(Pilot, Enforcer)!.ObjectiveComplete);

        long tower = LiveWorld
            .Find(fixture.Db.Path)!
            .Economy.Inspect(world =>
                Assert.Single(world.Filter<SavedMissionStructure>(structure => structure.MissionId == offer.Id)).NpcId
            );
        fixture.Kill(tower);
        Assert.False(fixture.Missions.Current(Pilot, Enforcer)!.ObjectiveComplete);
        long capsule = Assert.Single(Wave(fixture, offer.Id, 6));
        string? name = LiveWorld.Find(fixture.Db.Path)!.Economy.Inspect(world => world.Set<WorldNpc>().Find(capsule)!.Name);
        Assert.Equal("Tahamar's Capsule", name);
        fixture.Kill(capsule);
        Assert.True(fixture.Missions.Current(Pilot, Enforcer)!.ObjectiveComplete);
    }

    [Theory]
    [InlineData(3018921, 60015021, 3159, 3164)]
    [InlineData(3018920, 60015037, 3157, 3162)]
    [InlineData(3018935, 60015027, 3160, 3163)]
    [InlineData(3018923, 60015029, 3161, 3165)]
    public void RunnerDroneUsesSingleEnemyTrackerAndDeliversDocuments(long agent, int station, int previous, int mission)
    {
        const int runnerDrone = 30366;
        const int documents = 24734;
        using var fixture = Create(previous, agent: agent, station: station, combatScene: true);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(mission, offer.MissionId);
        var tracker = fixture.Handler<MissionTrackerHandler>();
        string Current() =>
            BlueMarshal.Text(
                Assert.IsType<List<object?>>(MissionFixture.Reply(fixture.Call("missionTrackerMgr", "GetMissionInfoItems", [agent])))[0]
            );
        Assert.Equal("TravelTo", Current());
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var flight = fixture.Context.Flight;
        flight.RefreshNpcs();
        var runner = Assert.Single(flight.VisibleNpcs, n => n.TypeId == runnerDrone);
        Assert.Equal(runner.Id, Assert.Single(Assert.Single(fixture.Missions.Tracking(Pilot)).Targets).ItemId);
        var damage = Assert.IsType<object?[]>(BlueMarshal.Decode(BlueMarshal.Encode(runner.Health.DamageState())));
        Assert.Equal(3, damage.Length);
        fixture.Context.Notifications.Clear();
        tracker.Advance(fixture.Context);
        var update = Assert.Single(fixture.Context.Notifications.OfType<MissionsUpdated>());
        var args = Assert.IsType<object?[]>(BlueMarshal.Decode(BlueMarshal.Encode(update.Arguments)));
        var fields = BlueRead.Fields(Assert.Single(Assert.IsType<List<object?>>(args[0])));
        Assert.Equal(
            new[] { "MissionFetch", "24734", "1" },
            Assert.IsType<List<object?>>(fields["info"]).Select(value => value is null ? null : BlueMarshal.Text(value))
        );
        Assert.Equal("MissionFetch", Current());
        fixture.Kill(Assert.Single(flight.VisibleNpcs, n => n.TypeId == 30365).Id);
        Assert.Empty(Items(fixture, documents));
        Assert.Equal("MissionFetch", Current());
        fixture.Kill(runner.Id);
        Assert.Equal(fixture.Context.Pilot.ShipId, Assert.Single(Items(fixture, documents)).LocationId);
        Assert.True(fixture.Missions.Current(Pilot, agent)!.ObjectiveComplete);
        Assert.Equal("FetchObjectAcquiredDungeonDone", Current());
    }

    private static MissionFixture Create(
        int previous,
        Action<CatalogDbContext>? configure = null,
        long agent = Enforcer,
        int station = EnforcerStation,
        bool combatScene = false
    )
    {
        MissionFixture fixture = new(
            live: true,
            combatScene: combatScene,
            configure: catalog =>
            {
                PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource);
                configure?.Invoke(catalog);
            }
        );
        using var world = LiveWorld.Find(fixture.Db.Path)!.Economy.Begin(new(pilots: [Pilot]));
        world.Pilots.Find(Pilot)!.ActiveShip.StationId = station;
        world.Add(
            new SavedMission
            {
                PilotId = Pilot,
                AgentId = agent,
                MissionId = previous,
                Level = 1,
                State = MissionState.Completed,
                OfferedAt = fixture.Clock.Now - 1,
                AcceptedAt = fixture.Clock.Now - 1,
                ClosedAt = fixture.Clock.Now - 1,
                ExpiresAt = long.MaxValue,
            }
        );
        world.Commit();
        return fixture;
    }

    private static long[] Wave(MissionFixture fixture, long mission, int wave) =>
        LiveWorld
            .Find(fixture.Db.Path)!
            .Economy.Inspect(world =>
                world
                    .Filter<SavedMissionMember>(member => member.MissionId == mission && member.Wave == wave)
                    .Select(member => member.NpcId)
                    .ToArray()
            );

    private static OwnedItem[] Items(MissionFixture fixture, int type) =>
        LiveWorld
            .Find(fixture.Db.Path)!
            .Economy.Inspect(world => world.Filter<OwnedItem>(item => item.OwnerId == Pilot && item.TypeId == type).ToArray());

    private static void Move(MissionFixture fixture, int system, SpacePosition position) =>
        fixture.Db.Store.SetPosition(fixture.Context.Pilot.ShipId, position, system);
}
