using System.Globalization;
using System.Text.Json;
using Eden.Data.Catalog;
using Eden.Data.Catalog.Agents;
using Eden.Data.World.Agents;
using Eden.Data.World.Characters;
using Eden.Data.World.Combat.Npcs;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Loot;
using Eden.Protocol.Agents;
using Eden.Protocol.Serialization;
using Eden.Server;
using Eden.World.Agents;
using Eden.World.Catalog;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed partial class MissionContentTests
{
    private static MissionContent Content()
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "content", "Agents", "missions-3662168.json"));
        return JsonSerializer.Deserialize<MissionContent>(stream, JsonSerializerOptions.Web)!;
    }

    public static TheoryData<int, int> NewCombatMissions => Cases(combat: true);

    public static TheoryData<int, int> DeliveryMissions => Cases(combat: false);

    private static TheoryData<int, int> Cases(bool combat)
    {
        TheoryData<int, int> cases = new();
        foreach (
            var mission in Content()
                .Missions.Where(m =>
                    combat
                        ? m.OfferOrder > 0
                            && !m.Waves.IsEmpty
                            && m.Chain is null
                            && !m.Containers.Any(container => container.CompletesOnTake)
                            && !IsUnauthorizedMilitaryPresence(m.MissionId)
                            && !IsNewSmugglerInterception(m.MissionId)
                            && m.MissionId != AttackOfTheDrones
                            && m.MissionId != MissionTrackingRules.SoftDrinkWarsAmarr
                            && m.MissionId is not (StopTheThiefLevelTwo or StopTheThiefLevelThree or StopTheThiefLevelFour)
                        : m.Waves.IsEmpty && !m.Mining && !m.Trade && m.Chain is null
                )
        )
        {
            cases.Add(mission.MissionId, mission.Level);
        }
        return cases;
    }

    [Fact]
    public void ExpandedContentLoadsEveryDefinitionAndCorrectsNuisanceFactionRosters()
    {
        using MissionFixture f = new();
        using CatalogDbContext catalog = new(new WorldDatabase(f.Db.Path).CatalogPath);
        var profiles = MissionCatalog.Read(catalog);
        Assert.Equal(Content().Missions.Length, profiles.Length);
        Assert.Equal(158, profiles.Count(p => p.Kind == MissionKind.Combat));
        Assert.Equal(288, profiles.Count(p => p.Kind == MissionKind.Courier));
        Assert.Equal(30, profiles.Count(p => p.Kind == MissionKind.Mining));
        Assert.Equal(54, profiles.Count(p => p.Kind == MissionKind.Trade));
        foreach (var profile in profiles)
        {
            Assert.NotEqual("Mission", profile.Name);
            Assert.NotEmpty(profile.Briefing);
            Assert.InRange(profile.Definition.Level, 1, 4);
        }
        foreach (var (id, faction, npc) in new[] { (916, 500010, "Pithi Arrogator"), (920, 500011, "Gistii Nomad") })
        {
            var profile = profiles.Single(p => p.Definition.MissionId == id);
            Assert.Equal(faction, profile.EnemyFaction);
            int type = catalog.Set<ItemType>().Single(t => t.Name == npc).Id;
            Assert.Contains(type, profile.Definition.Waves.SelectMany(w => w.Groups).SelectMany(g => g.Types));
        }
    }

    [Theory]
    [MemberData(nameof(NewCombatMissions))]
    public async Task EveryNewCombatVariantHasWorkingObjectivesCargoAndExactlyOnceTurnIn(int id, int level)
    {
        using var f = Create(id, level, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        Assert.Equal(id, offer.MissionId);
        using CatalogDbContext catalog = new(new WorldDatabase(f.Db.Path).CatalogPath);
        var profile = MissionCatalog.Find(catalog, id);
        foreach (var site in f.Missions.Sites(offer.SystemId))
        {
            f.Missions.Arrive(offer.SystemId, site.Position);
            f.Missions.Arrive(offer.SystemId, site.Position);
        }
        using (WorldDbContext world = new(f.Db.Path))
        {
            int initial = profile.Definition.Waves.GroupBy(w => w.RoomId).Sum(room => room.First().Groups.Sum(g => g.Count));
            Assert.Equal(initial, world.Set<SavedMissionMember>().Count());
            Assert.Equal(profile.Definition.Structures.Length, world.Set<SavedMissionStructure>().Count());
        }
        Assert.False(Current(f).ObjectiveComplete);
        long last = 0;
        if (profile.Definition.Structures.Any(structure => structure.CompletesMission))
        {
            using (WorldDbContext world = new(f.Db.Path))
            {
                last = world.Set<SavedMissionStructure>().Single(s => s.MissionId == offer.Id && s.CompletesMission).NpcId;
            }
            f.Kill(last);
            Assert.True(Current(f).CombatComplete);
            if (profile.CargoType != 0)
            {
                Assert.False(Current(f).ObjectiveComplete);
                var obj = Assert.Single(
                    f.Missions.Sites(offer.SystemId).SelectMany(s => s.Objects),
                    o => MissionContainerRules.IsContainer(o.Id)
                );
                Move(f, offer.SystemId, obj.Position);
                var containers = f.Services.GetRequiredService<IPilotMissionContainers>();
                var cargo = Assert.Single(containers.Read(MissionFixture.PilotId, obj.Id).Items);
                Assert.Equal(profile.CargoQuantity, cargo.Quantity);
                containers.Take(MissionFixture.PilotId, f.Context.Pilot.ShipId, new([cargo.Id], obj.Id, (int)InventoryFlag.Cargo, null));
                Assert.Empty(containers.Read(MissionFixture.PilotId, obj.Id).Items);
            }
        }
        else
        {
            long[] required;
            using (WorldDbContext world = new(f.Db.Path))
            {
                required = world
                    .Set<SavedMissionMember>()
                    .Where(m => m.MissionId == offer.Id && (m.Required || m.CompletesMission))
                    .OrderBy(m => m.NpcId)
                    .Select(m => m.NpcId)
                    .AsEnumerable()
                    .Concat(
                        world
                            .Set<SavedMissionStructure>()
                            .Where(s => s.MissionId == offer.Id && s.Required)
                            .OrderBy(s => s.NpcId)
                            .Select(s => s.NpcId)
                    )
                    .ToArray();
            }
            Assert.NotEmpty(required);
            foreach (long target in required)
            {
                last = target;
                f.Kill(target);
                if (target != required[^1])
                {
                    Assert.False(Current(f).CombatComplete);
                    using WorldDbContext world = new(f.Db.Path);
                    Assert.Empty(world.Set<OwnedItem>().Where(i => i.TypeId == profile.CargoType));
                }
            }
            Assert.True(Current(f).CombatComplete);
            if (profile.CargoType != 0)
            {
                Assert.False(Current(f).ObjectiveComplete);
                var wrecks = f.Services.GetRequiredService<IWrecks>();
                var wreck = wrecks.List(offer.SystemId, f.Clock.Now).Single(w => w.SourceId == last);
                Move(f, offer.SystemId, wreck.Position);
                var cargo = Assert.Single(
                    wrecks.Read(MissionFixture.PilotId, wreck.Id, f.Clock.Now).Items,
                    i => i.TypeId == profile.CargoType
                );
                Assert.Equal(profile.CargoQuantity, cargo.Quantity);
                wrecks.Take(MissionFixture.PilotId, f.Context.Pilot.ShipId, wreck.Id, [cargo.Id], null, f.Clock.Now);
            }
        }
        Assert.True(Current(f).ObjectiveComplete);
        f.Dock(MissionFixture.StationId);
        await LiveWorld.Find(f.Db.Path)!.FlushAsync();
        f.StopResident();
        using var reopened = ServerServices.Build(new(f.Db.Path), f.Clock, liveWorld: true);
        var missions = reopened.GetRequiredService<IPilotMissions>();
        Assert.True(missions.Current(MissionFixture.PilotId, MissionFixture.AgentId)!.ObjectiveComplete);
        Assert.Equal(
            MissionState.Completed,
            missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id).Offer!.State
        );
        Assert.Throws<InvalidDataException>(() =>
            missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id)
        );
        using WorldDbContext check = new(f.Db.Path);
        Assert.Empty(check.Set<OwnedItem>().Where(i => i.TypeId == profile.CargoType));
        Assert.Empty(missions.Sites(offer.SystemId));
    }

    [Theory]
    [InlineData(11665, 17576)]
    [InlineData(17576, 11665)]
    public void ThreatFromAfarRequiresBothTheFighterAndTheBattery(int firstTarget, int secondTarget)
    {
        const int amarrThreatFromAfar = 2232;
        using var f = Create(amarrThreatFromAfar, 1, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        Assert.Equal(amarrThreatFromAfar, offer.MissionId);
        var journal = BlueRead.Tuple(MissionFixture.Reply(f.Call("agentMgr", "GetMyJournalDetails", [])), 2);
        var row = BlueRead.Tuple(Assert.Single(Assert.IsType<List<object?>>(journal[0])), 10);
        var bookmarks = Assert
            .IsType<List<object?>>(row[6])
            .Select(item => BlueRead.Fields(Assert.IsType<BlueInstance>(item).State))
            .ToArray();
        Assert.Equal(new[] { "dungeon", "objective.destination" }, bookmarks.Select(b => BlueMarshal.Text(b["locationType"])));
        var home = bookmarks[1];
        Assert.Equal(1L, home["isAgentBase"]);
        Assert.Equal((long)MissionFixture.StationId, home["itemID"]);
        Assert.Null(MissionBookmarkRules.Resolve(offer, MissionBookmarkRole.Destination, offer.SystemId));
        var site = Assert.Single(f.Missions.Sites(offer.SystemId));
        Assert.Empty(site.Gates);
        f.Missions.Arrive(offer.SystemId, site.Position);
        var targets = GatedMissionWave(f, offer.Id, 0).ToDictionary(member => member.TypeId);
        Assert.Equal(2, targets.Count);
        SpacePosition Spawn(int type) =>
            LiveWorld
                .Find(f.Db.Path)!
                .Economy.Inspect(world =>
                {
                    var npc = world.Set<WorldNpc>().Find(targets[type].Id)!;
                    return new SpacePosition(npc.X, npc.Y, npc.Z);
                });
        var battery = Spawn(17576);
        Assert.Equal(site.Position + new SpacePosition(-38639, 0, 1517), battery);
        Assert.InRange(Spawn(11665).DistanceTo(battery), 1499, 1501);
        Move(f, offer.SystemId, site.Position);
        var tracker = f.Handler<MissionTrackerHandler>();
        tracker.Advance(f.Context);
        f.Context.Notifications.Clear();
        f.Kill(targets[firstTarget].Id);
        tracker.Advance(f.Context);
        Assert.Empty(f.Context.Notifications.OfType<MissionsUpdated>());
        Assert.False(Current(f).ObjectiveComplete);
        f.Kill(targets[secondTarget].Id);
        tracker.Advance(f.Context);
        var update = Assert.Single(Assert.Single(f.Context.Notifications.OfType<MissionsUpdated>()).Updates);
        Assert.Equal(home["agentID"], update.AgentId);
        Assert.Equal(MissionObjectiveKind.Complete, update.Objective!.Kind);
        var goals = MissionFixture.Reply(f.Call("missionTrackerMgr", "GetAllMissionObjectives", [offer.Agent.Id]));
        var final = BlueRead.Tuple(Assert.Single(Assert.IsType<List<object?>>(goals)), 2);
        Assert.Equal("AllObjectivesComplete", BlueMarshal.Text(final[0]));
        Assert.True(Current(f).ObjectiveComplete);
        var destination = MissionBookmarkRules.Resolve(Current(f), MissionBookmarkRole.Destination, offer.SystemId);
        Assert.Equal(home["itemID"], destination!.TargetId);
        f.Dock(MissionFixture.StationId);
        var turnIn = f.Missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id);
        Assert.Equal(MissionState.Completed, turnIn.Offer!.State);
    }

    [Fact]
    public void SoftDrinkWarsRequiresRecoveringTheFormulaFromGalinsContainer()
    {
        const int formula = 28828;
        const int rookie = 11679;
        const int paladin = 24904;
        const int fighter = 11673;
        const long pilot = MissionFixture.PilotId;
        using var f = Create(MissionTrackingRules.SoftDrinkWarsAmarr, 1, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        Assert.Equal("Soft Drink Wars", offer.Name);
        Assert.Equal(2492, offer.DungeonId);
        Assert.Equal(6_900_000, offer.Rewards.IskCents);
        Assert.Equal(80, offer.Rewards.LoyaltyPoints);
        Assert.Equal(6_200_000, offer.Bonus!.IskCents);
        Assert.Equal(TimeSpan.FromHours(2).Ticks, offer.Bonus.WindowTicks);
        Assert.Equal(formula, offer.Retrieval!.TypeId);
        var sites = f.Missions.Sites(offer.SystemId);
        var lobby = sites.Single(site => site.RoomId == 19687);
        var encounter = sites.Single(site => site.RoomId == 19688);
        var gate = AssertContentGate(lobby, encounter, 874709, requiresClear: true);
        var live = LiveWorld.Find(f.Db.Path)!;
        MissionObjectiveKind Track(SpacePosition position) =>
            MissionTrackingRules.Read(Assert.Single(f.Missions.Tracking(pilot)), offer.SystemId, null, position).Current.Kind;
        void Advance(int seconds)
        {
            f.Clock.AdvanceWallTime(TimeSpan.FromSeconds(seconds));
            f.Services.GetRequiredService<IMissionReinforcements>().Advance();
        }
        f.Missions.Arrive(offer.SystemId, lobby.Position);
        PlaceInGatedMission(f, offer.SystemId, gate.Position);
        Assert.Equal(MissionObjectiveKind.GoToGate, Track(gate.Position));
        var opening = GatedMissionWave(f, offer.Id, 0);
        var guards = opening.Where(m => m.TypeId == rookie).ToArray();
        Assert.Equal(3, guards.Length);
        var fleeing = Assert.Single(opening, m => m.TypeId == paladin);
        Advance(6);
        Assert.NotNull(live.Economy.Inspect(world => PilotMissionStore.DepartureTransit(world.Set<WorldNpc>().Find(fleeing.Id)!)));
        Advance(5);
        Assert.True(live.Economy.Inspect(world => world.Set<WorldNpc>().Find(fleeing.Id)!.RetiredAt.HasValue));
        f.Kill(guards[0].Id);
        f.Kill(guards[1].Id);
        Assert.Throws<InvalidDataException>(() => f.Missions.Gate(pilot, gate.Id));
        f.Kill(guards[2].Id);
        var destination = f.Missions.Gate(pilot, gate.Id).Destination;
        f.Missions.Arrive(offer.SystemId, destination);
        PlaceInGatedMission(f, offer.SystemId, destination);
        Assert.Equal(MissionObjectiveKind.Fetch, Track(destination));
        var enemies = GatedMissionWave(f, offer.Id, 1);
        Assert.Equal(2, enemies.Count(m => m.TypeId == rookie));
        var leader = Assert.Single(enemies, m => m.TypeId == fighter);
        var galin = Assert.Single(enemies, m => m.TypeId == paladin);
        Assert.Equal("Galin Famis", live.Economy.Inspect(world => world.Set<WorldNpc>().Find(galin.Id)!.Name));
        Assert.Equal("Mercenary Leader", live.Economy.Inspect(world => world.Set<WorldNpc>().Find(leader.Id)!.Name));
        Assert.Empty(GatedMissionWave(f, offer.Id, 2));
        Advance(5);
        var reinforcements = GatedMissionWave(f, offer.Id, 2);
        Assert.Equal(3, reinforcements.Count(m => m.TypeId == rookie));
        var loot = f.Services.GetRequiredService<IWrecks>();
        foreach (var member in enemies.Concat(reinforcements).Where(m => m.Id != galin.Id))
        {
            f.Kill(member.Id);
        }
        Assert.False(Current(f).CombatComplete);
        Assert.DoesNotContain(loot.List(offer.SystemId, f.Clock.Now), item => JetcanRules.IsJetcan(item.Id));
        f.Kill(galin.Id);
        Assert.True(Current(f).CombatComplete);
        Assert.False(Current(f).ObjectiveComplete);
        var can = Assert.Single(loot.List(offer.SystemId, f.Clock.Now), item => JetcanRules.IsJetcan(item.Id));
        PlaceInGatedMission(f, offer.SystemId, can.Position);
        var cargo = Assert.Single(loot.Read(pilot, can.Id, f.Clock.Now).Items);
        Assert.Equal(formula, cargo.TypeId);
        Assert.Equal(1, cargo.Quantity);
        loot.Take(pilot, f.Context.Pilot.ShipId, can.Id, [cargo.Id], null, f.Clock.Now);
        Assert.Equal(MissionObjectiveKind.ReturnCargo, Track(can.Position));
        f.Dock(MissionFixture.StationId);
        var result = f.Missions.Act(pilot, offer.Agent.Id, MissionAction.Complete, offer.Id);
        Assert.Equal(MissionState.Completed, result.Offer!.State);
        Assert.Empty(f.Missions.Sites(offer.SystemId));
    }

    private static MissionFixture Create(
        int id,
        int level,
        int division,
        bool live = false,
        long? issuerCorporation = null,
        bool combatScene = false
    )
    {
        var f = new MissionFixture(
            level,
            division,
            live: live,
            combatScene: combatScene,
            configure: catalog =>
            {
                var mission = catalog.Require(CatalogData.Client.Missions, (long)id);
                long corporation =
                    issuerCorporation
                    ?? mission.CorporationID
                    ?? (
                        mission.FactionID is > 0
                            ? catalog.Require(CatalogData.Client.Factions, mission.FactionID.Value).CorporationID
                            : null
                    )
                    ?? 1000044;
                string key = MissionFixture.AgentId.ToString(CultureInfo.InvariantCulture);
                string storylineKey = MissionFixture.StorylineId.ToString(CultureInfo.InvariantCulture);
                catalog.Database.ExecuteSql(
                    $"""
                    UPDATE SourceRecord SET Data=json_set(Data,'$.corporationID',{corporation})
                    WHERE Dataset='client/npccharacters' AND Key IN ({key},{storylineKey})
                    """
                );
                string missionKey = id.ToString(CultureInfo.InvariantCulture);
                string prerequisite = Content().Missions.Single(m => m.MissionId == id).Storyline
                    ? (2911 + level).ToString(CultureInfo.InvariantCulture)
                    : missionKey;
                catalog.Database.ExecuteSql(
                    $"""
                    DELETE FROM SourceRecord WHERE Dataset='client/missions' AND Key NOT IN ({missionKey},{prerequisite})
                    """
                );
                catalog.Database.ExecuteSqlRaw("UPDATE ItemType SET Capacity=100000 WHERE Id=601");
            }
        );
        using WorldDbContext world = new(f.Db.Path);
        world.Add(
            new SavedNpcStanding
            {
                PilotId = MissionFixture.PilotId,
                SourceId = MissionFixture.AgentId,
                Value = 8,
            }
        );
        world.SaveChanges();
        return f;
    }

    private static MissionOffer Current(MissionFixture f) => f.Missions.Current(MissionFixture.PilotId, MissionFixture.AgentId)!;

    private static void Move(MissionFixture f, int system, SpacePosition position)
    {
        f.Db.Store.SetPosition(f.Context.Pilot.ShipId, position, system);
        f.Context.ChangeShip(f.Db.Store.FindPilot(1000001)!);
    }
}
