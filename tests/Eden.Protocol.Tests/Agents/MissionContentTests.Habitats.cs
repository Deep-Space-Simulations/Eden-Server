using Eden.Data.World.Agents;
using Eden.Data.World.Combat.Npcs;
using Eden.Gameplay.Agents;
using Eden.Protocol.Agents;
using Eden.Protocol.Exploration;
using Eden.Protocol.Serialization;
using Eden.Server;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed partial class MissionContentTests
{
    private const int HabitatType = 19715;
    private const int BloodHabitat = 1183;
    private const int CorpiiFollower = 16936;

    [Fact]
    public void BloodHabitatReturnsToAgentUsingJournalCachedBeforeKill()
    {
        using var f = Create(BloodHabitat, 1, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        string service = $"@agent:{offer.Agent.Id}";
        var journal = BlueRead.Tuple(MissionFixture.Reply(f.Call(service, "GetMyJournalDetails", [])), 2);
        var row = BlueRead.Tuple(Assert.Single(Assert.IsType<List<object?>>(journal[0])), 10);
        var cached = Assert.IsType<List<object?>>(row[6]).Select(item => BlueRead.Fields(Assert.IsType<BlueInstance>(item).State)).ToArray();
        Assert.Equal(new[] { "dungeon", "objective.destination" }, cached.Select(b => BlueMarshal.Text(b["locationType"])));
        var home = cached[1];
        Assert.Equal(1L, home["isAgentBase"]);
        Assert.Equal((long)MissionFixture.StationId, home["itemID"]);
        Assert.Equal((long)offer.Agent.SystemId!.Value, home["solarsystemID"]);
        Assert.Null(MissionBookmarkRules.Resolve(offer, MissionBookmarkRole.Destination, offer.SystemId));
        var room = Assert.Single(f.Missions.Sites(offer.SystemId), site => site.RoomId == 13856);
        f.Missions.Arrive(offer.SystemId, room.Position);
        Move(f, offer.SystemId, room.Position);
        var tracker = f.Handler<MissionTrackerHandler>();
        tracker.Advance(f.Context);
        var target = Assert.Single(Assert.Single(f.Missions.Tracking(MissionFixture.PilotId)).Targets);
        f.Context.Notifications.Clear();
        f.Kill(target.ItemId);
        tracker.Advance(f.Context);
        var change = Assert.Single(Assert.Single(f.Context.Notifications.OfType<MissionsUpdated>()).Updates);
        Assert.Equal(home["agentID"], change.AgentId);
        Assert.Equal(MissionObjectiveKind.Complete, change.Objective!.Kind);
        var destination = MissionBookmarkRules.Resolve(Current(f), MissionBookmarkRole.Destination, offer.Agent.SystemId.Value);
        Assert.Equal(home["itemID"], destination!.TargetId);
        Assert.Equal(MissionState.Accepted, Current(f).State);
    }

    [Fact]
    public void BloodHabitatTracksGateAndNamedStructureThroughWarp()
    {
        using var f = Create(BloodHabitat, 1, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        var gate = Assert.Single(f.Missions.Sites(offer.SystemId).SelectMany(site => site.Gates));
        var scene = f.Handler<CombatAnomalyHandler>();
        var tracker = f.Handler<MissionTrackerHandler>();
        f.Relocate(offer.SystemId, gate.Position);
        scene.Advance(f.Context);
        tracker.Advance(f.Context);
        Assert.Equal(new[] { "GoToGate", $"{gate.Id}" }, Read());
        Assert.Null(MissionFixture.Reply(f.Call("keeper", "ActivateAccelerationGate", [gate.Id])));
        bool seen = false;
        for (int step = 0; step < 90; step++)
        {
            f.Clock.Seconds++;
            f.Context.Flight.Checkpoint();
            scene.Advance(f.Context);
            tracker.Advance(f.Context);
            if (f.Context.Flight.InWarp && Read()[0] == "Destroy")
            {
                seen = true;
            }
            if (seen && !f.Context.Flight.InWarp)
            {
                break;
            }
        }
        Assert.True(seen);
        Assert.False(f.Context.Flight.InWarp);
        var target = Assert.Single(Assert.Single(f.Missions.Tracking(MissionFixture.PilotId)).Targets);
        Assert.Equal(new[] { "Destroy", "19715", $"{target.ItemId}", "149223" }, Read());
        Assert.Contains(f.Context.Notifications.OfType<MissionsUpdated>(), update =>
            update.Updates.Any(row => row.Objective?.TargetId == target.ItemId));
        Assert.False(Current(f).ObjectiveComplete);

        string[] Read() =>
            Assert.IsType<List<object?>>(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [MissionFixture.AgentId])))
                .Select(BlueMarshal.Text)
                .ToArray();
    }

    [Theory]
    [InlineData(3, 5, 1)]
    [InlineData(4, 0, 2)]
    public void BloodHabitatReinforcesEachOpeningGroupOnceAndAcceptsSurvivingGuards(int first, int second, int firstWave)
    {
        using var f = Create(BloodHabitat, 1, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        Assert.Equal(BloodHabitat, offer.MissionId);
        Assert.Null(offer.Retrieval);
        Assert.Null(offer.Cargo);
        var sites = f.Missions.Sites(offer.SystemId);
        Assert.Equal(2, sites.Count);
        Assert.Single(sites.SelectMany(site => site.Gates));
        foreach (var site in sites)
        {
            f.Missions.Arrive(offer.SystemId, site.Position);
        }
        var target = Assert.Single(Assert.Single(f.Missions.Tracking(MissionFixture.PilotId)).Targets);
        Assert.Equal(HabitatType, target.TypeId);
        var opening = AttackDroneMembers(f, offer.Id).OrderBy(n => n.Slot).ToArray();
        Assert.Equal(6, opening.Length);
        f.Kill(opening[first].Id, commit: false);
        Assert.Equal(6, AttackDroneMembers(f, offer.Id).Length);
        f.Kill(opening[first].Id);
        var after = AttackDroneMembers(f, offer.Id);
        Assert.Equal(10, after.Length);
        Assert.Equal(4, after.Count(n => n.Wave == firstWave));
        foreach (var npc in after.Where(n => n.Alive && (n.Wave == firstWave || (n.Slot < 4) == (first < 4))))
        {
            f.Kill(npc.Id);
        }
        Assert.Equal(10, AttackDroneMembers(f, offer.Id).Length);
        Assert.False(Current(f).ObjectiveComplete);
        f.Kill(opening[second].Id);
        var all = AttackDroneMembers(f, offer.Id);
        Assert.Equal(14, all.Length);
        Assert.Equal(4, all.Count(n => n.Wave == 3 - firstWave));
        Assert.All(
            all,
            npc =>
            {
                Assert.False(npc.Required);
                Assert.Equal(CorpiiFollower, npc.TypeId);
            }
        );
        foreach (var guard in all.Where(n => n.Wave == 0 && n.Alive))
        {
            f.Kill(guard.Id);
        }
        Assert.Equal(4, AttackDroneMembers(f, offer.Id).Count(n => n.Alive));
        Assert.False(Current(f).ObjectiveComplete);
        f.Kill(target.ItemId);
        Assert.True(Current(f).ObjectiveComplete);
        f.Dock(MissionFixture.StationId);
        Assert.Equal(
            MissionState.Completed,
            f.Missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id).Offer!.State
        );
    }

    [Theory]
    [InlineData(319, true)]
    [InlineData(494, true)]
    [InlineData(226, false)]
    [InlineData(227, false)]
    [InlineData(12, false)]
    public void MissionStructuresAdmitDestructibleGroupsAndRejectScenery(int groupId, bool expected) =>
        Assert.Equal(expected, MissionStructureRules.IsDestructibleGroup(groupId));

    [Theory]
    [InlineData(1180, 1, 14)]
    [InlineData(1181, 1, 14)]
    [InlineData(1177, 2, 19)]
    [InlineData(1179, 2, 18)]
    [InlineData(1199, 2, 18)]
    [InlineData(1201, 2, 16)]
    [InlineData(1566, 2, 16)]
    public async Task HabitatCompletionRequiresTheStructureAndSurvivesResidentRollbackAndCheckpoint(int id, int level, int guards)
    {
        using var f = Create(id, level, MissionRules.SecurityDivision, live: true);
        var offer = f.Accept(f.Request());
        var sites = f.Missions.Sites(offer.SystemId);
        Assert.Equal(2, sites.Count);
        foreach (var site in sites)
        {
            f.Missions.Arrive(offer.SystemId, site.Position);
        }
        long habitat;
        long[] enemies;
        using (WorldDbContext world = new(f.Db.Path))
        {
            var structure = Assert.Single(world.Set<SavedMissionStructure>());
            Assert.True(structure.Required);
            Assert.True(structure.CompletesMission);
            habitat = structure.NpcId;
            var npc = world.Set<WorldNpc>().Find(habitat)!;
            Assert.Equal(HabitatType, npc.TypeId);
            Assert.Equal("Habitat", npc.Name);
            enemies = world.Set<SavedMissionMember>().Select(m => m.NpcId).ToArray();
            Assert.Equal(guards, enemies.Length);
            Assert.All(world.Set<SavedMissionMember>(), m => Assert.False(m.Required));
        }
        var entry = Assert.Single(f.Missions.Tracking(MissionFixture.PilotId));
        var target = Assert.Single(entry.Targets);
        Assert.Equal(habitat, target.ItemId);
        Assert.Equal(HabitatType, target.TypeId);
        Move(f, offer.SystemId, entry.Rooms.OrderBy(room => room.DistanceTo(target.Position)).First());
        var tracker = f.Handler<MissionTrackerHandler>();
        tracker.Advance(f.Context);
        var wire = Assert.IsType<List<object?>>(
            MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [MissionFixture.AgentId]))
        );
        Assert.Equal("Destroy", BlueMarshal.Text(wire[0]));
        Assert.Single(f.Context.Notifications.OfType<MissionsUpdated>());
        foreach (long enemy in enemies)
        {
            f.Kill(enemy);
        }
        Assert.False(Current(f).ObjectiveComplete);
        f.Dock(MissionFixture.StationId);
        Assert.Throws<InvalidDataException>(() =>
            f.Missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id)
        );
        Assert.Equal(MissionState.Accepted, Current(f).State);
        f.Kill(habitat, commit: false);
        Assert.False(Current(f).ObjectiveComplete);
        using (WorldDbContext world = new(f.Db.Path))
        {
            Assert.Null(world.Set<SavedMissionStructure>().Find(habitat)!.DestroyedAt);
            Assert.Null(world.Set<WorldNpc>().Find(habitat)!.DestroyedAt);
        }
        f.Context.Notifications.Clear();
        f.Kill(habitat);
        tracker.Advance(f.Context);
        Assert.Single(f.Context.Notifications.OfType<MissionsUpdated>());
        wire = Assert.IsType<List<object?>>(
            MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [MissionFixture.AgentId]))
        );
        Assert.Equal("AllObjectivesComplete", BlueMarshal.Text(wire[0]));
        f.Context.Notifications.Clear();
        tracker.Advance(f.Context);
        Assert.Empty(f.Context.Notifications);
        await LiveWorld.Find(f.Db.Path)!.FlushAsync();
        f.StopResident();
        using var reopened = ServerServices.Build(new(f.Db.Path), f.Clock, liveWorld: true);
        var missions = reopened.GetRequiredService<IPilotMissions>();
        var saved = missions.Current(MissionFixture.PilotId, MissionFixture.AgentId)!;
        Assert.True(saved.ObjectiveComplete);
        Assert.Equal(offer.Id, saved.Id);
        Assert.Equal(offer.Rewards, saved.Rewards);
        foreach (var site in missions.Sites(saved.SystemId))
        {
            missions.Arrive(saved.SystemId, site.Position);
        }
        using (WorldDbContext world = new(f.Db.Path))
        {
            Assert.Equal(guards, world.Set<SavedMissionMember>().Count());
            Assert.NotNull(world.Set<SavedMissionStructure>().Find(habitat)!.DestroyedAt);
            Assert.NotNull(world.Set<WorldNpc>().Find(habitat)!.DestroyedAt);
        }
        Assert.Equal(
            MissionState.Completed,
            missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id).Offer!.State
        );
        Assert.Throws<InvalidDataException>(() =>
            missions.Act(MissionFixture.PilotId, MissionFixture.AgentId, MissionAction.Complete, offer.Id)
        );
    }
}
