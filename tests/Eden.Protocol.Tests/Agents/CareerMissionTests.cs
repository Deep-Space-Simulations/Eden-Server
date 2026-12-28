using Eden.Data.World.Agents;
using Eden.Data.World.Combat;
using Eden.Data.World.Combat.Npcs;
using Eden.Data.World.Inventory;
using Eden.Data.World.Market;
using Eden.Data.World.Skills;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Propulsion;
using Eden.Gameplay.Repair;
using Eden.Protocol.Agents;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Tests.Persistence;
using Eden.Server;
using Eden.World.Agents;
using Eden.World.Catalog;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed class CareerMissionTests
{
    private const long Pilot = MissionFixture.PilotId;
    private const long Soldier = 3019471;
    private const int Station = 60015001;
    private const int Ibis = 601;
    private const int CaldariFrigate = 3330;

    [Fact]
    public void EveryPinnedCareerAgentBindsItsCompleteChain()
    {
        using var fixture = Create();
        using CatalogDbContext catalog = new(new WorldDatabase(fixture.Db.Path).CatalogPath);
        var agents = fixture.Services.GetRequiredService<INpcDirectory>().Agents().Where(a => a.Type == AgentType.Career).ToArray();
        Assert.Equal(100, agents.Length);
        HashSet<int> definitions = [];
        foreach (var agent in agents)
        {
            var chain = CareerMissionCatalog.ForAgent(catalog, agent);
            Assert.Equal(agent.DivisionId == 26 ? 5 : 10, chain.Count);
            var root = Assert.Single(chain, part => part.Chain!.PreviousMissionId == 0);
            var profile = MissionCatalog.Find(catalog, root.MissionId);
            Assert.True(MissionCatalog.ChainAvailable(catalog, profile, agent));
            Assert.True(fixture.Missions.Information(Pilot, agent.Id).MissionAvailable);
            definitions.UnionWith(chain.Select(part => part.MissionId));
        }
        Assert.Equal(180, definitions.Count);
    }

    [Fact]
    public async Task SoldierOffersTheNextStageOnceAndSettlesTheMissionShipLossAcrossCheckpoint()
    {
        using var fixture = Create();
        var live = LiveWorld.Find(fixture.Db.Path)!;
        var missions = fixture.Missions;
        Move(live, Station);
        var last = MissionFixture.Reply(fixture.Call("agentMgr", "GetCompletedCareerAgentIDs", [new List<object?> { Soldier }]));
        Assert.False(Assert.IsType<bool>(Assert.IsType<Dictionary<long, object?>>(last)[Soldier]));
        var root = fixture.Request(Soldier);
        Assert.True(root.NonExpiring);
        Assert.Equal(15104, root.MissionId);
        var accepted = fixture.Accept(root);
        Assert.Equal(long.MaxValue, accepted.ExpiresAt);
        string service = $"@agent:{Soldier}";
        var briefing = BlueRead.Fields(MissionFixture.Reply(fixture.Call(service, "GetMissionBriefingInfo", [])));
        Assert.Null(briefing["Expiration Time"]);
        var details = BlueRead.Fields(MissionFixture.Reply(fixture.Call(service, "GetMissionJournalInfo", [Pilot, (long)root.MissionId])));
        Assert.Null(details["expirationTime"]);
        var target = missions.Sites(root.SystemId).Single(s => s.Id == root.Id && s.Started == false);
        missions.Arrive(root.SystemId, target.Position);
        for (int wave = 1; wave <= 3; wave++)
        {
            var enemies = live.Economy.Inspect(world =>
                world
                    .Filter<Eden.Data.World.Combat.Npcs.WorldNpc>(npc =>
                        npc.EncounterId == root.Id + MissionRules.FirstSiteId && npc.DestroyedAt == null
                    )
                    .Select(npc => npc.Id)
                    .ToArray()
            );
            Assert.Equal(wave, enemies.Length);
            foreach (long enemy in enemies)
            {
                fixture.Kill(enemy);
            }
        }
        var first = missions.Act(Pilot, Soldier, MissionAction.Complete, root.Id);
        var second = Assert.IsType<MissionOffer>(first.Continuation);
        Assert.Equal(15108, second.MissionId);
        Assert.Throws<InvalidDataException>(() => missions.Act(Pilot, Soldier, MissionAction.Complete, root.Id));
        var gift = Assert.Single(missions.Act(Pilot, Soldier, MissionAction.Accept, second.Id).Items);
        Assert.Equal(second.CareerGift!.TypeId, gift.Item.TypeId);
        Assert.Throws<InvalidDataException>(() => missions.Act(Pilot, Soldier, MissionAction.Accept, second.Id));
        var fleet = fixture.Services.GetRequiredService<IPilotFleet>();
        long sacrificial = Assert.Single(fleet.Assemble(Pilot, [gift.Item.Id], null).ShipIds);
        long original = live.Economy.Inspect(world => world.Pilots.Find(Pilot)!.ActiveShipId);
        using (var world = live.Economy.Begin(new(pilots: [Pilot])))
        {
            var skill =
                world.Set<PilotSkill>().Find(Pilot, CaldariFrigate)
                ?? world.Add(new PilotSkill { PilotId = Pilot, TypeId = CaldariFrigate }).Entity;
            skill.Points = Math.Max(skill.Points, 500);
            world.Commit();
        }
        fleet.Board(Pilot, sacrificial, original);
        var objective = missions.Sites(second.SystemId).Single(s => s.Id == second.Id && s.CareerVisit is not null);
        missions.Arrive(second.SystemId, objective.Position);
        long[] ActiveEscorts() => live.Economy.Inspect(world =>
            world.Filter<WorldNpc>(npc =>
                npc.EncounterId == MissionRules.FirstSiteId + second.Id
                && npc.Role == NpcRole.Pirate
                && npc.DestroyedAt == null
                && npc.RetiredAt == null
            ).Select(npc => npc.Id).ToArray()
        );
        Assert.NotEmpty(ActiveEscorts());
        Move(live, Station, second.SystemId, objective.CareerVisit!.Position);
        Assert.True(missions.VisitCareerSite(Pilot, second.SystemId, second.Id));
        Assert.Empty(ActiveEscorts());
        Assert.True(missions.Current(Pilot, Soldier)!.ObjectiveComplete);
        live.Economy.Inspect(world =>
        {
            var loss = world.Set<ShipLoss>().Find(sacrificial)!;
            Assert.Equal(Pilot, loss.PilotId);
            Assert.Equal(loss.CapsuleId, world.Pilots.Find(Pilot)!.ActiveShipId);
            return true;
        });
        await live.FlushAsync();
        fixture.StopResident();
        using var reopened = ServerServices.Build(new(fixture.Db.Path), fixture.Clock, liveWorld: true);
        var restored = reopened.GetRequiredService<IPilotMissions>();
        Assert.True(restored.Current(Pilot, Soldier)!.ObjectiveComplete);
        live = LiveWorld.Find(fixture.Db.Path)!;
        Move(live, Station);
        Assert.Equal(15112, restored.Act(Pilot, Soldier, MissionAction.Complete, second.Id).Continuation!.MissionId);
        Assert.Empty(restored.CompletedCareerAgents(Pilot, new HashSet<long> { Soldier }));
    }

    [Theory]
    [InlineData(15102, 3019469)]
    [InlineData(15103, 3019477)]
    [InlineData(15104, 3019471)]
    [InlineData(15105, 3019474)]
    public void TheSwapTracksTheEntranceGateThenHostiles(int missionId, long agent)
    {
        using var fixture = Create();
        int station = fixture.Services.GetRequiredService<INpcDirectory>().Agent(agent)!.StationId!.Value;
        Move(LiveWorld.Find(fixture.Db.Path)!, station);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(missionId, offer.MissionId);

        string[] Current() =>
            Assert
                .IsType<List<object?>>(MissionFixture.Reply(fixture.Call("missionTrackerMgr", "GetMissionInfoItems", [agent])))
                .Select(value => BlueMarshal.Text(value!))
                .ToArray();

        Assert.Equal("TravelTo", Current()[0]);
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var rooms = fixture.Missions.Sites(offer.SystemId).Where(site => site.Id == offer.Id).ToArray();
        var gate = Assert.Single(rooms.SelectMany(room => room.Gates));
        Assert.Equal(new[] { "GoToGate", $"{gate.Id}" }, Current());

        fixture.Relocate(offer.SystemId, gate.Destination);
        fixture.Missions.Arrive(offer.SystemId, gate.Destination);
        Assert.Equal(new[] { "DestroyAll" }, Current());
    }

    [Fact]
    public void AngelOfMercyTracksTheGateThenTheHideout()
    {
        const int station = 60015021;
        const long agent = 3019469;
        using var fixture = Create();
        var live = LiveWorld.Find(fixture.Db.Path)!;
        Move(live, station);
        SeedStages(live, fixture.Clock.Now, agent, station, 15102);
        var offer = fixture.Accept(fixture.Request(agent));
        Assert.Equal(15107, offer.MissionId);
        string[] Current() =>
            Assert
                .IsType<List<object?>>(MissionFixture.Reply(fixture.Call("missionTrackerMgr", "GetMissionInfoItems", [agent])))
                .Select(value => BlueMarshal.Text(value!))
                .ToArray();
        fixture.Relocate(offer.SystemId, offer.Position);
        fixture.Missions.Arrive(offer.SystemId, offer.Position);
        var rooms = fixture.Missions.Sites(offer.SystemId).Where(s => s.Id == offer.Id).ToArray();
        var gate = Assert.Single(rooms.SelectMany(s => s.Gates));
        Assert.Equal(new[] { "GoToGate", $"{gate.Id}" }, Current());
        var room = Assert.Single(rooms, s => s.CareerVisit is not null);
        fixture.Relocate(offer.SystemId, room.Position);
        fixture.Missions.Arrive(offer.SystemId, room.Position);
        var target = Assert.Single(room.Objects, body => body.Id == room.CareerVisit!.ObjectId);
        Assert.Equal(new[] { "Approach", $"{target.TypeId}", $"{target.Id}" }, Current());
    }

    [Fact]
    public void NavaiRepairCompletesBeforeVesselWarpsAway()
    {
        const int deepari = 60015021;
        const long navai = 3019469;
        using var fixture = Create();
        var live = LiveWorld.Find(fixture.Db.Path)!;
        Move(live, deepari);
        SeedStages(live, fixture.Clock.Now, navai, deepari, 15102, 15107, 15111);
        var offer = fixture.Request(navai);
        Assert.Equal(15116, offer.MissionId);
        long module = AcceptAndFit(fixture, live, navai, offer, InventoryFlag.HighSlot0);
        var target = VisitTarget(fixture, live, deepari, offer, 32471);
        var store = fixture.Services.GetRequiredService<IPilotRemoteRepairing>();
        var encounters = fixture.Services.GetRequiredService<INpcEncounters>();
        NpcContact Vessel() => Assert.Single(encounters.List(offer.SystemId, fixture.Clock.Now), n => n.Id == target.Id);
        RemoteRepairCycle Start() =>
            store.Start(Pilot, module, DogmaEffect.RemoteArmorRepair, target.Id, new HashSet<long> { target.Id }, fixture.Clock.Now).Cycle;
        void Finish(RemoteRepairCycle cycle)
        {
            fixture.Clock.AdvanceWallTime(TimeSpan.FromTicks(cycle.CompletesAt - fixture.Clock.Now));
            store.CompleteCareer(Pilot, cycle, fixture.Clock.Now);
        }
        var entry = Assert.Single(fixture.Missions.Tracking(Pilot), e => e.Offer.Id == offer.Id);
        var objective = MissionTrackingRules.Read(entry, offer.SystemId, null, entry.Rooms[0]).Current;
        double Damage() => live.Economy.Inspect(world => world.Set<WorldNpc>().Find(target.Id)!.ArmorDamage);
        double initial = Damage();
        var position = live.Economy.Inspect(world => world.Set<WorldNpc>().Find(target.Id)!);
        Move(live, deepari, offer.SystemId, new SpacePosition(position.X + 11800, position.Y, position.Z));
        var first = Start();
        store.CompleteCareer(Pilot, first, first.CompletesAt - 1);
        Assert.False(fixture.Missions.Current(Pilot, navai)!.ObjectiveComplete);
        Finish(first);
        Assert.True(fixture.Missions.Current(Pilot, navai)!.ObjectiveComplete);
        Assert.Equal(NpcNavigationState.Travelling, Vessel().Navigation?.State);
        Assert.InRange(initial - Damage(), 1, 4);
        double once = Damage();
        store.CompleteCareer(Pilot, first, fixture.Clock.Now);
        Assert.Equal(once, Damage());
        Move(live, deepari, offer.SystemId, new SpacePosition(position.X + 500, position.Y, position.Z));
        Assert.Equal(target.Id, objective.TargetId);
        var row = Assert.IsType<List<object?>>(MissionFixture.Reply(new MissionTrackerObjectiveReply(objective, true)));
        Assert.Equal("dunTriggerEffectActivated", BlueMarshal.Text(row[0]));
        Assert.Equal(325, Convert.ToInt32(Assert.Single(Assert.IsType<List<object?>>(row[1]))));
        Assert.Equal(0, offer.Rewards.IskCents);
        Assert.Equal(10500000, offer.Bonus!.IskCents);
        Assert.Equal(16069, offer.ItemReward!.TypeId);
        // Observed gameplay logged its second and third repairs 9 and 12 seconds after the first.
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(6));
        Finish(Start());
        Finish(Start());
        Assert.Null(Vessel().Warp);
        Assert.Equal(48, once - Damage(), 5);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(1));
        var departing = Vessel();
        Assert.NotNull(departing.Warp);
        Assert.Equal(NpcNavigationState.Warping, departing.Navigation?.State);
        Assert.Throws<InvalidDataException>(() => Start());
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(6));
        Assert.DoesNotContain(encounters.List(offer.SystemId, fixture.Clock.Now), n => n.Id == target.Id);
        Move(live, deepari);
        var balance = live.Economy.Inspect(world => world.Set<PilotWallet>().Find(Pilot)?.Cents ?? 0);
        var preview = fixture.Missions.StandingGains(Pilot, offer);
        var result = fixture.Missions.Act(Pilot, navai, MissionAction.Complete, offer.Id);
        Assert.Equal(balance + 9345000, result.BalanceCents);
        Assert.Equal(15119, result.Continuation!.MissionId);
        var agent = Assert.Single(result.Standings, s => s.SourceId == navai);
        var corp = Assert.Single(result.Standings, s => s.SourceId == offer.Agent.CorporationId);
        Assert.Equal(preview[navai], agent.After - agent.Before, 6);
        Assert.Equal(preview[corp.SourceId], corp.After - corp.Before, 6);
        Assert.True(agent.After - agent.Before > 8 * (corp.After - corp.Before));
    }

    [Fact]
    public void NavaiDisruptionKeepsPirateAndReleasesEscorts()
    {
        const int deepari = 60015021;
        const long navai = 3019469;
        const int rookie = 30379;
        using var fixture = Create();
        var live = LiveWorld.Find(fixture.Db.Path)!;
        Move(live, deepari);
        SeedStages(live, fixture.Clock.Now, navai, deepari, 15102, 15107);
        var tackle = fixture.Request(navai);
        Assert.Equal(15111, tackle.MissionId);
        long disruptor = AcceptAndFit(fixture, live, navai, tackle, InventoryFlag.MediumSlot0);
        var pirate = VisitTarget(fixture, live, deepari, tackle, 2010);
        var tackleStore = fixture.Services.GetRequiredService<IPilotTackle>();
        Assert.Throws<InvalidDataException>(() =>
            tackleStore.Activate(Pilot, disruptor, DogmaEffect.WarpDisruptor, pirate, new HashSet<long>(), fixture.Clock.Now)
        );
        var actors = live.Economy.Inspect(world =>
            world.Filter<WorldNpc>(n => n.EncounterId == MissionRules.FirstSiteId + tackle.Id && n.RetiredAt == null).ToArray()
        );
        Assert.Equal(2, actors.Count(n => n.TypeId == rookie));
        Assert.Equal(NpcRole.Pirate, actors.Single(n => n.Id == pirate.Id).Role);
        Assert.False(fixture.Missions.Current(Pilot, navai)!.ObjectiveComplete);
        var entry = Assert.Single(fixture.Missions.Tracking(Pilot), e => e.Offer.Id == tackle.Id);
        var state = MissionTrackingRules.Read(entry, tackle.SystemId, null, entry.Rooms[0]);
        Assert.Equal(pirate.Id, state.Current.TargetId);
        foreach (bool text in new[] { false, true })
        {
            var row = Assert.IsAssignableFrom<IList<object?>>(MissionFixture.Reply(new MissionTrackerObjectiveReply(state.Current, text)));
            Assert.Equal("dunTriggerEffectActivated", BlueMarshal.Text(row[0]));
            Assert.Equal(52, Convert.ToInt32(Assert.Single(Assert.IsType<List<object?>>(row[1]))));
            Assert.Equal(2010, text ? int.Parse(BlueMarshal.Text(row[2])!) : Convert.ToInt32(row[2]));
            Assert.Equal(pirate.Id, Convert.ToInt64(Assert.Single(Assert.IsType<List<object?>>(row[3]))));
        }
        _ = tackleStore.Activate(Pilot, disruptor, DogmaEffect.WarpDisruptor, pirate, new HashSet<long> { pirate.Id }, fixture.Clock.Now);
        Assert.True(fixture.Missions.Current(Pilot, navai)!.ObjectiveComplete);

        live.Economy.Inspect(world =>
        {
            Assert.Null(world.Set<WorldNpc>().Find(pirate.Id)!.RetiredAt);
            Assert.NotNull(world.Set<NpcAggression>().Find(pirate.Id));
            foreach (var escort in actors.Where(n => n.TypeId == rookie))
            {
                var npc = world.Set<WorldNpc>().Find(escort.Id)!;
                Assert.NotNull(npc.RetiredAt);
                Assert.Null(npc.DestroyedAt);
            }
            return true;
        });
        var ship = live.Economy.Inspect(world => world.Pilots.Find(Pilot)!.ActiveShipId);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromSeconds(15));
        var combat = fixture.Services.GetRequiredService<INpcCombat>();
        Assert.NotNull(combat.Fire(Pilot, ship, pirate.Id, SpacePosition.Zero, fixture.Clock.Now, 0.05, 1));
        var contact = Assert.Single(
            fixture.Services.GetRequiredService<INpcEncounters>().List(tackle.SystemId, fixture.Clock.Now),
            n => n.Id == pirate.Id
        );
        Assert.NotNull(contact.Navigation);
        Move(live, deepari);
        Assert.Equal(15116, fixture.Missions.Act(Pilot, navai, MissionAction.Complete, tackle.Id).Continuation!.MissionId);
    }

    [Fact]
    public void SoldierModuleLessonsRequireTheMatchingTargetAndPaidRepairCycle()
    {
        using var fixture = Create();
        var live = LiveWorld.Find(fixture.Db.Path)!;
        Move(live, Station);
        SeedCompletedStages(live, fixture.Clock.Now, 15104, 15108);
        var tackle = fixture.Request(Soldier);
        long disruptor = AcceptAndFit(fixture, live, Soldier, tackle, InventoryFlag.MediumSlot0);
        var pirate = VisitTarget(fixture, live, Station, tackle, 2010);
        var tackleStore = fixture.Services.GetRequiredService<IPilotTackle>();
        Assert.Throws<InvalidDataException>(() =>
            tackleStore.Activate(Pilot, disruptor, DogmaEffect.WarpDisruptor, pirate, new HashSet<long>(), fixture.Clock.Now)
        );
        _ = tackleStore.Activate(Pilot, disruptor, DogmaEffect.WarpDisruptor, pirate, new HashSet<long> { pirate.Id }, fixture.Clock.Now);
        Assert.True(fixture.Missions.Current(Pilot, Soldier)!.ObjectiveComplete);

        Move(live, Station);
        var repair = fixture.Missions.Act(Pilot, Soldier, MissionAction.Complete, tackle.Id).Continuation!;
        Assert.Equal(15115, repair.MissionId);
        long repairer = AcceptAndFit(fixture, live, Soldier, repair, InventoryFlag.HighSlot0);
        var vessel = VisitTarget(fixture, live, Station, repair, 32471);
        var repairStore = fixture.Services.GetRequiredService<IPilotRemoteRepairing>();
        var activation = repairStore.Start(
            Pilot,
            repairer,
            DogmaEffect.RemoteShieldBoost,
            vessel.Id,
            new HashSet<long> { vessel.Id },
            fixture.Clock.Now
        );
        Assert.True(activation.Cycle.CareerTarget);
        repairStore.CompleteCareer(Pilot, activation.Cycle, activation.Cycle.CompletesAt - 1);
        Assert.False(fixture.Missions.Current(Pilot, Soldier)!.ObjectiveComplete);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromTicks(activation.Cycle.CompletesAt - fixture.Clock.Now));
        repairStore.CompleteCareer(Pilot, activation.Cycle, fixture.Clock.Now);
        Assert.True(fixture.Missions.Current(Pilot, Soldier)!.ObjectiveComplete);
    }

    [Fact]
    public void SoldierRetriesTheFailedStageAfterDowntimeWithItsCompletedPredecessor()
    {
        using var fixture = Create();
        var live = LiveWorld.Find(fixture.Db.Path)!;
        Move(live, Station);
        SeedCompletedStages(live, fixture.Clock.Now, 15104, 15108);
        var offer = fixture.Accept(fixture.Request(Soldier));
        var site = Assert.Single(fixture.Missions.Sites(offer.SystemId), site => site.Id == offer.Id);
        fixture.Missions.Arrive(offer.SystemId, site.Position);
        var target = live.Economy.Inspect(world =>
            Assert.Single(world.Filter<WorldNpc>(npc => npc.EncounterId == MissionRules.FirstSiteId + offer.Id))
        );

        fixture.Kill(target.Id);
        Assert.Equal(MissionState.Failed, fixture.Missions.Current(Pilot, Soldier)!.State);
        fixture.Clock.AdvanceWallTime(TimeSpan.FromMinutes(659));
        Assert.False(fixture.Missions.Access(Pilot, Soldier).Allowed);
        Assert.Throws<InvalidDataException>(() => fixture.Request(Soldier));

        fixture.Clock.AdvanceWallTime(TimeSpan.FromMinutes(1));
        var retry = fixture.Request(Soldier);
        Assert.NotEqual(offer.Id, retry.Id);
        Assert.Equal(offer.MissionId, retry.MissionId);
        Assert.Equal(MissionState.Accepted, fixture.Accept(retry).State);
    }

    private static long AcceptAndFit(MissionFixture fixture, LiveWorld live, long agent, MissionOffer offer, InventoryFlag flag)
    {
        long id = Assert.Single(fixture.Missions.Act(Pilot, agent, MissionAction.Accept, offer.Id).Items).Item.Id;
        using var world = live.Economy.Begin(new(pilots: [Pilot]));
        var module = world.Set<OwnedItem>().Find(id)!;
        module.LocationId = world.Pilots.Find(Pilot)!.ActiveShipId;
        module.Singleton = true;
        module.Online = true;
        module.FlagId = (int)flag;
        world.Commit();
        return id;
    }

    private static TackleTarget VisitTarget(MissionFixture fixture, LiveWorld live, int station, MissionOffer offer, int type)
    {
        var site = Assert.Single(fixture.Missions.Sites(offer.SystemId), s => s.Id == offer.Id);
        fixture.Missions.Arrive(offer.SystemId, site.Position);
        var npc = live.Economy.Inspect(world =>
            Assert.Single(world.Filter<WorldNpc>(n => n.EncounterId == MissionRules.FirstSiteId + offer.Id && n.TypeId == type))
        );
        Move(live, station, offer.SystemId, new SpacePosition(npc.X + 500, npc.Y, npc.Z));
        return new(npc.Id, TackleTargetKind.Npc);
    }

    private static void SeedCompletedStages(LiveWorld live, long now, params int[] stages) =>
        SeedStages(live, now, Soldier, Station, stages);

    private static void SeedStages(LiveWorld live, long now, long agent, int station, params int[] stages)
    {
        using var world = live.Economy.Begin(new(pilots: [Pilot]));
        foreach (int stage in stages)
        {
            world.Add(
                new SavedMission
                {
                    PilotId = Pilot,
                    AgentId = agent,
                    MissionId = stage,
                    Level = 1,
                    State = MissionState.Completed,
                    OfferedAt = now,
                    AcceptedAt = now,
                    ClosedAt = now,
                    ExpiresAt = long.MaxValue,
                    DestinationStation = station,
                    SystemId = 30001389,
                    ObjectiveComplete = true,
                }
            );
        }
        world.Commit();
    }

    private static MissionFixture Create() =>
        new(
            live: true,
            configure: catalog =>
            {
                string path = catalog.Database.GetDbConnection().DataSource;
                PassiveCatalogFixture.LoadCareerMissions(path);
                PassiveCatalogFixture.LoadSmallHulls(path, new HashSet<int> { Ibis });
            }
        );

    private static void Move(LiveWorld live, int station, int? system = null, SpacePosition? position = null)
    {
        using var world = live.Economy.Begin(new(pilots: [Pilot]));
        var ship = world.Pilots.Find(Pilot)!.ActiveShip;
        ship.StationId = station;
        if (position is { } point)
        {
            var saved = world.Positions.Find(ship.Id) ?? world.Add(new Eden.Data.World.Docking.FlightPosition { ShipId = ship.Id }).Entity;
            saved.SystemId = system;
            saved.X = point.X;
            saved.Y = point.Y;
            saved.Z = point.Z;
        }
        else if (world.Positions.Find(ship.Id) is { } current)
        {
            world.Remove(current);
        }
        world.Commit();
    }
}
