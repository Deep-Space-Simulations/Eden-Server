using Eden.Data.World.Docking;
using Eden.Data.World.Exploration;
using Eden.Data.World.Inventory;
using Eden.Data.World.Skills;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Bookmarks;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Mining;
using Eden.Infrastructure.Operations;
using Eden.Protocol.Agents;
using Eden.Protocol.Bookmarks;
using Eden.Protocol.Docking;
using Eden.Protocol.Exploration;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Skills;
using Eden.Protocol.Tests.Exploration;
using Eden.Protocol.Tests.Fixtures;
using Eden.Protocol.Tests.PilotSessions;
using Eden.World.Agents;
using Eden.World.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed class CareerExplorerTests
{
    private const long Pilot = MissionFixture.PilotId;
    private const long Agent = 3019446; // Ketandia Iosos, Deepari.
    private const int DataAnalyzer = 27014;
    private const int RelicAnalyzer = 27019;
    private const int AnomalyContainer = 32353;
    private const int DataContainer = 32369;
    private const int RelicContainer = 32367;
    private const int GasContainer = 32379;

    [Theory]
    [InlineData(22052)]
    [InlineData(22053)]
    public async Task ExplorerTourDeliversEntranceGateObjectiveBeforeEmergencyReturnEnds(int logoutRoomId)
    {
        const long account = 1000001;
        const long client = 42;
        using MissionFixture f = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        int station = f.Services.GetRequiredService<INpcDirectory>().Agent(Agent)!.StationId!.Value;
        f.Dock(station);
        var anomaly = f.Accept(f.Request(Agent));
        Recover(f, anomaly, AnomalyContainer);
        var tour = Next(f, anomaly, station, 14991);
        var rooms = f.Missions.Sites(tour.SystemId).Where(site => site.Id == tour.Id).ToDictionary(site => site.RoomId);
        var lobby = rooms[22052];
        var gate = Assert.Single(lobby.Gates);
        var logoutPoint = rooms[logoutRoomId].Position + new SpacePosition(2_000, 0, 0);
        var returnPoint = logoutRoomId == lobby.RoomId ? logoutPoint : lobby.Position;
        f.Relocate(tour.SystemId, logoutPoint);
        using (var leaving = f.Services.CreateScope())
        {
            var pilot = f.Db.Store.FindPilot(account)!;
            using var flight = leaving.ServiceProvider.GetRequiredService<FlightSessionFactory>().Create(pilot);
            flight.Snapshot();
        }
        f.Clock.Seconds += (int)CrimewatchRules.NormalLogoffDuration.TotalSeconds;
        f.Services.GetRequiredService<IEmergencyWarpTicks>().Advance();

        using var scope = f.Services.CreateScope();
        var services = scope.ServiceProvider;
        var saved = f.Db.Store.FindPilot(account)!;
        using PilotCallContext context = new(
            account,
            saved.Account,
            [saved],
            services.GetRequiredService<FlightSessionFactory>().Create,
            client,
            SignedSettings.Empty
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
        var updates = services.GetRequiredService<PilotUpdateCoordinator>();
        var skills = services.GetRequiredService<SkillHandler>();
        PilotSessionCalls calls = new(
            context,
            output,
            services.GetRequiredService<PilotCallRouter>(),
            updates,
            skills,
            f.Clock,
            _ => { },
            account,
            client
        );
        PilotSessionTick ticks = new(
            f.Clock,
            updates,
            skills,
            services.GetRequiredService<IAsteroidField>(),
            services.GetRequiredService<IPilotOperationScope>(),
            anomalies: services.GetRequiredService<CombatAnomalyHandler>()
        );
        await calls.ProcessAsync(PilotServicesTests.Request("charUnboundMgr", "SelectCharacterID", [Pilot]));
        Assert.NotEqual(logoutPoint, context.Pilot.Position);
        for (int step = 0; step < 90 && context.Flight.ReturningFromEmergencyWarp; step++)
        {
            f.Clock.Seconds++;
            await ticks.AdvanceAsync(context, output, _ => { }, account, client);
        }
        Assert.Equal(returnPoint, context.Pilot.Position);
        Assert.False(context.Flight.InWarp);

        var expected = new[] { "GoToGate", FormattableString.Invariant($"{gate.Id}") };
        int tracker = packets.FindIndex(packet =>
            EventName(packet) == "OnMissionsUpdated"
            && Assert
                .IsType<List<object?>>(Arguments(packet)[0])
                .Select(BlueRead.Fields)
                .Any(row =>
                    Equals(row["agentID"], Agent) && row["info"] is List<object?> info && info.Select(BlueRead.Text).SequenceEqual(expected)
                )
        );
        int warpEnd = packets.FindIndex(packet =>
            EventName(packet) == "DoDestinyUpdate"
            && Assert
                .IsType<List<object?>>(Arguments(packet)[0])
                .Select(update => BlueRead.Tuple(BlueRead.Tuple(update, 2)[1], 2))
                .Any(command =>
                    BlueRead.Text(command[0]) == "OnSpecialFX"
                    && BlueRead.Tuple(command[1], 9) is [long id, _, _, _, _, var effect, _, false, _]
                    && id == context.Pilot.ShipId
                    && BlueRead.Text(effect) == "effects.Warping"
                )
        );
        Assert.True(tracker >= 0 && warpEnd > tracker, $"Tracker packet {tracker}, warp-end packet {warpEnd}.");

        static string? EventName(IncomingMachoPacket packet) =>
            packet.Name == PilotSessionWire.PacketNamespace + "Notification" ? BlueRead.Text(packet.Destination()[1]) : null;

        static object?[] Arguments(IncomingMachoPacket packet) =>
            Assert.IsType<object?[]>(BlueRead.Tuple(BlueRead.Tuple(BlueMarshal.Decode(packet.CallBytes()), 2)[1], 2)[1]);
    }

    [Fact]
    public async Task ExplorerTourDeliversGateObjectivesBeforeArrivalWarpEnds()
    {
        const long account = 1000001;
        const long client = 42;
        using MissionFixture f = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        int station = f.Services.GetRequiredService<INpcDirectory>().Agent(Agent)!.StationId!.Value;
        f.Dock(station);
        var anomaly = f.Accept(f.Request(Agent));
        Recover(f, anomaly, AnomalyContainer);
        var tour = Next(f, anomaly, station, 14991);
        var context = f.Context;
        var rooms = f.Missions.Sites(tour.SystemId).Where(site => site.Id == tour.Id).ToDictionary(site => site.RoomId);
        var lobby = rooms[22052];
        var supply = rooms[22053];
        var lobbyGate = Assert.Single(lobby.Gates);
        var supplyGate = Assert.Single(supply.Gates);
        var crate = Assert.Single(supply.Objects, item => item.TypeId == 32347);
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

        await calls.ProcessAsync(PilotServicesTests.Request("ship", "Undock", [context.Pilot.ShipId]));
        Assert.NotNull(context.Pilot.Position);
        context.Flight.Snapshot();
        await output.FlushFlightUpdatesAsync();
        Assert.Equal("TravelTo", BlueRead.Text(CurrentObjective()[0]));

        packets.Clear();
        var agent = context.Reference($"@agent:{Agent}");
        await calls.ProcessAsync(PilotServicesTests.Request(null, "WarpToLocation", ["dungeon", 0L, 0d, false, null, null], agent.Id));
        Assert.Equal(false, MissionFixture.Reply(f.Call("missionTrackerMgr", "IsInActiveDungeonID", [Agent])));
        await FinishWarp();
        var lobbyTrace = Trace(lobbyGate.Id, lobbyGate.Id);

        f.Relocate(tour.SystemId, lobbyGate.Position);
        await ticks.AdvanceAsync(context, output, _ => { }, account, client);
        packets.Clear();
        await calls.ProcessAsync(PilotServicesTests.Request("keeper", "ActivateAccelerationGate", [lobbyGate.Id]));
        await FinishWarp();
        var supplyTrace = Trace(supplyGate.Id, crate.Id);

        Assert.True(lobbyTrace.Objective >= 0 && lobbyTrace.Objective < lobbyTrace.WarpEnd, $"Lobby arrival packets: {lobbyTrace}");
        Assert.True(supplyTrace.Objective >= 0 && supplyTrace.Objective < supplyTrace.WarpEnd, $"Supply arrival packets: {supplyTrace}");
        Assert.True(supplyTrace.Contact >= 0 && supplyTrace.Contact < supplyTrace.WarpEnd, $"Supply contact packets: {supplyTrace}");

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
                        Equals(row["agentID"], Agent)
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
            Assert.IsType<List<object?>>(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [Agent])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplorerSuppliesTransferNotifiesCargoObjective(bool lootAll)
    {
        const long account = 1000001;
        const long client = 42;
        const int launcherType = 17938;
        using MissionFixture f = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        int station = f.Services.GetRequiredService<INpcDirectory>().Agent(Agent)!.StationId!.Value;
        f.Dock(station);
        var anomaly = f.Accept(f.Request(Agent));
        Recover(f, anomaly, AnomalyContainer);
        var tour = Next(f, anomaly, station, 14991);
        var room = f.Missions.Sites(tour.SystemId).Single(site => site.Id == tour.Id && site.RoomId == 22053);
        var crate = Assert.Single(room.Objects, item => item.TypeId == 32347);
        f.Relocate(tour.SystemId, crate.Position);
        var context = f.Context;
        context.Flight.RefreshAnomalies([crate]);
        var containers = f.Services.GetRequiredService<IPilotMissionContainers>();
        var supplies = containers.Read(Pilot, crate.Id).Items;
        var launcher = Assert.Single(supplies, item => item.TypeId == launcherType);
        var cargo = f.Services.GetRequiredService<IPilotInventory>();
        Assert.DoesNotContain(cargo.List(Pilot, context.Pilot.ShipId), item => item.TypeId == launcherType);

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
        PilotSessionCalls calls = new(
            context,
            output,
            f.Handler<PilotCallRouter>(),
            f.Handler<PilotUpdateCoordinator>(),
            f.Handler<SkillHandler>(),
            f.Clock,
            _ => { },
            account,
            client
        );
        await calls.ProcessAsync(PilotServicesTests.Request("invbroker", "GetInventoryFromId", [crate.Id, false]));
        var container = context.Reference($"@missioncontainer:{crate.Id}", PilotBindingLifetime.Location);
        await calls.ProcessAsync(PilotServicesTests.Request(null, "List", [], container.Id));
        Assert.DoesNotContain(packets, packet => packet.Name.EndsWith(".ErrorResponse", StringComparison.Ordinal));
        Assert.DoesNotContain(packets, packet => EventName(packet) == "OnItemsChanged");

        long shipId = context.Pilot.ShipId;
        await calls.ProcessAsync(PilotServicesTests.Request("invbroker", "GetInventoryFromId", [shipId, false]));
        var ship = context.Reference($"{InventoryHandler.ShipInventoryPrefix}{shipId}", PilotBindingLifetime.Location);
        packets.Clear();
        object itemSelection = lootAll ? supplies.Select(item => (object?)item.Id).ToList() : launcher.Id;
        await calls.ProcessAsync(PilotServicesTests.Request(null, lootAll ? "MultiAdd" : "Add", [itemSelection, crate.Id], ship.Id));
        Assert.DoesNotContain(packets, packet => packet.Name.EndsWith(".ErrorResponse", StringComparison.Ordinal));
        var stored = Assert.Single(cargo.List(Pilot, shipId), item => item.TypeId == launcherType);
        Assert.Equal((launcher.Id, 1, (int)InventoryFlag.Cargo), (stored.Id, stored.Quantity, stored.FlagId));
        Assert.DoesNotContain(containers.Read(Pilot, crate.Id).Items, item => item.Id == launcher.Id);

        var notices = packets.Where(packet => EventName(packet) == "OnItemsChanged").Select(packet => packet.CallBytes()).ToArray();
        Assert.Equal(lootAll ? supplies.Count : 1, notices.Length);
        Assert.DoesNotContain(packets, packet => EventName(packet) == "OnItemChange");
        // The inbound decoder intentionally cannot load the outbound blue.DBRow reduction.
        var expected = (lootAll ? supplies : [launcher]).Select(PickupPayload);
        Assert.Equal(expected.Select(Convert.ToHexString).Order(), notices.Select(Convert.ToHexString).Order());

        byte[] PickupPayload(InventoryItem item)
        {
            object?[] arguments =
            [
                new List<object?> { InventoryRow.From(item with { LocationId = shipId }).ToBlue() },
                new Dictionary<long, object?> { [(long)InventoryColumn.Location] = crate.Id },
                null,
            ];
            return BlueMarshal.Encode(new object?[] { 0, new object?[] { 1, arguments } });
        }

        static string? EventName(IncomingMachoPacket packet) =>
            packet.Name == PilotSessionWire.PacketNamespace + "Notification" ? BlueRead.Text(packet.Destination()[1]) : null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplorerTourRestoresTravelAfterWarpingOutAndUndocking(bool refreshOnLanding)
    {
        const long account = 1000001;
        const long client = 42;
        using MissionFixture f = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        int station = f.Services.GetRequiredService<INpcDirectory>().Agent(Agent)!.StationId!.Value;
        f.Dock(station);
        var anomaly = f.Accept(f.Request(Agent));
        Recover(f, anomaly, AnomalyContainer);
        var tour = Next(f, anomaly, station, 14991);
        var context = f.Context;
        var tracker = f.Handler<MissionTrackerHandler>();
        var supply = Assert.Single(f.Missions.Sites(tour.SystemId), site => site.Id == tour.Id && site.RoomId == 22053);

        f.Relocate(tour.SystemId, supply.Position);
        tracker.Advance(context);
        var gate = CurrentObjective().Select(BlueRead.Text).ToArray();
        Assert.Equal("GoToGate", gate[0]);
        context.Notifications.Clear();

        Assert.Null(MissionFixture.Reply(f.Call("beyonce", "CmdWarpToStuff", ["item", (long)station])));
        for (int step = 0; step < 90 && !context.Flight.InWarp; step++)
        {
            AdvanceFlight();
        }
        Assert.True(context.Flight.InWarp);
        Assert.DoesNotContain(context.Notifications, notification => notification is MissionsUpdated);
        Assert.Equal(gate, CurrentObjective().Select(BlueRead.Text));

        for (int step = 0; step < 90 && context.Flight.InWarp; step++)
        {
            AdvanceFlight();
        }
        Assert.False(context.Flight.InWarp);
        Assert.DoesNotContain(context.Notifications, notification => notification is MissionsUpdated);
        var travel = new[] { "TravelTo", FormattableString.Invariant($"{tour.SystemId}") };
        if (refreshOnLanding)
        {
            Assert.Equal(travel, CurrentObjective().Select(BlueRead.Text));
            tracker.Advance(context);
            Assert.DoesNotContain(context.Notifications, notification => notification is MissionsUpdated);
        }

        f.Relocate(tour.SystemId, context.Pilot.Home.Position);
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
        PilotSessionCalls calls = new(
            context,
            output,
            f.Handler<PilotCallRouter>(),
            f.Handler<PilotUpdateCoordinator>(),
            f.Handler<SkillHandler>(),
            f.Clock,
            _ => { },
            account,
            client
        );

        var park = context.Reference("beyonce", PilotBindingLifetime.Location);
        await calls.ProcessAsync(PilotServicesTests.Request(null, "CmdDock", [(long)station, context.Pilot.ShipId], park.Id));
        Assert.Null(context.Pilot.Position);
        var dockedUpdates = packets.Where(IsTrackerUpdate).ToArray();
        if (refreshOnLanding)
        {
            Assert.Empty(dockedUpdates);
        }
        else
        {
            var service = BlueRead.Tuple(BlueMarshal.Decode(Assert.Single(dockedUpdates).CallBytes()), 2);
            var args = BlueRead.Tuple(BlueRead.Tuple(service[1], 2)[1], 1);
            var row = BlueRead.Fields(Assert.Single(Assert.IsType<List<object?>>(args[0])));
            Assert.Equal(Agent, row["agentID"]);
            Assert.Equal(travel, Assert.IsType<List<object?>>(row["info"]).Select(BlueRead.Text));
        }

        packets.Clear();
        await calls.ProcessAsync(PilotServicesTests.Request("ship", "Undock", [context.Pilot.ShipId]));
        Assert.Single(packets, packet => packet.Name.EndsWith(".SessionChangeNotification", StringComparison.Ordinal));
        Assert.NotNull(context.Pilot.Position);
        Assert.Null(MissionFixture.Reply(f.Call("keeper", "GetCurrentDungeonForCharacter", [])));
        Assert.Equal(false, MissionFixture.Reply(f.Call("missionTrackerMgr", "IsInActiveDungeonID", [Agent])));
        Assert.DoesNotContain(packets, IsTrackerUpdate);
        Assert.Equal(travel, CurrentObjective().Select(BlueRead.Text));

        static bool IsTrackerUpdate(IncomingMachoPacket packet) =>
            packet.Name == PilotSessionWire.PacketNamespace + "Notification"
            && BlueRead.Text(packet.Destination()[1]) == "OnMissionsUpdated";

        List<object?> CurrentObjective() =>
            Assert.IsType<List<object?>>(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [Agent])));

        void AdvanceFlight()
        {
            f.Clock.Seconds++;
            context.Flight.Checkpoint();
            tracker.Advance(context);
        }
    }

    [Fact]
    public void ExplorerTourIntroducesRulieAfterWarpAndUpdatesHerWindowInEachPocket()
    {
        const long guide = 3015787;
        using MissionFixture f = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        int station = f.Services.GetRequiredService<INpcDirectory>().Agent(Agent)!.StationId!.Value;
        f.Dock(station);
        var anomaly = f.Accept(f.Request(Agent));
        Recover(f, anomaly, AnomalyContainer);
        var tour = Next(f, anomaly, station, 14991);
        var rooms = f.Missions.Sites(tour.SystemId).Where(site => site.Id == tour.Id).ToDictionary(site => site.RoomId);
        var tracker = f.Handler<CombatAnomalyHandler>();
        var objectives = f.Handler<MissionTrackerHandler>();

        f.Relocate(tour.SystemId, tour.Position + new SpacePosition(1_000_000, 0, 0));
        tracker.Advance(f.Context);
        Assert.DoesNotContain(f.Context.Notifications, n => n.Name == "OnIncomingAgentMessage");
        Assert.Equal("TravelTo", BlueMarshal.Text(CurrentObjective()[0]));
        Assert.IsType<PilotCallResult.Success>(f.Call($"@agent:{Agent}", "WarpToLocation", ["dungeon", 0L, 0d, false, null, null]));
        FinishWarp();
        var contact = Assert.Single(rooms[22052].Objects, item => item.TypeId == 32348);
        Assert.Equal(guide, contact.AgentId);
        Assert.Equal(tour.Position + new SpacePosition(5000, -2000, 0), contact.Position);
        Assert.NotNull(f.Context.Flight.FindBookmarkObject(contact.Id));
        var slim = Assert.Single(
            f.Context.Flight.Updates.Select(update => update.Command)
                .OfType<DestinyCommand.AddBalls>()
                .SelectMany(command => command.Addition.Slims)
                .OfType<StaticSlimItem>(),
            item => item.Body.Id == contact.Id
        );
        var wireSlim = Assert.IsType<BlueInstance>(BlueMarshal.Decode(BlueMarshal.Encode(slim)));
        var fields = BlueRead.Fields(wireSlim.State);
        Assert.Equal(guide, fields["charID"]);
        Assert.Equal(1000130L, fields["corpID"]);
        AssertMessage(124536);

        Assert.NotNull(MissionFixture.Reply(f.Call($"@agent:{guide}", "GetAgentLocationWrap", [])));
        const int observerAccount = 1000002;
        var observer = f.Db.Store.FindPilot(observerAccount)!;
        f.Db.Store.SetPosition(observer.ShipId, tour.Position, tour.SystemId);
        observer = f.Db.Store.FindPilot(observerAccount)!;
        using PilotCallContext observerContext = new(
            observerAccount,
            observer.Account,
            [observer],
            selected => new FlightSession(f.Db.Store, selected, f.Clock, new(), f.Db.Objects, missions: f.Missions),
            43,
            SignedSettings.Empty
        );
        observerContext.Select(observer);
        observerContext.Flight.Snapshot();
        using var observerScope = f.Services.CreateScope();
        observerScope.ServiceProvider.GetRequiredService<CombatAnomalyHandler>().Advance(observerContext);
        Assert.Null(observerContext.Flight.FindBookmarkObject(contact.Id));
        Assert.DoesNotContain(observerContext.Notifications, n => n.Name == "OnIncomingAgentMessage");

        tracker.Advance(f.Context);
        Assert.DoesNotContain(f.Context.Notifications, n => n.Name == "OnIncomingAgentMessage");
        foreach (
            var (fromRoom, toRoom, message) in new[]
            {
                (22052, 22053, 124439),
                (22053, 22056, 124396),
                (22056, 22055, 124395),
                (22055, 22057, 124397),
            }
        )
        {
            var gate = Assert.Single(rooms[fromRoom].Gates);
            f.Relocate(tour.SystemId, gate.Position);
            tracker.Advance(f.Context);
            Assert.Null(MissionFixture.Reply(f.Call("keeper", "ActivateAccelerationGate", [gate.Id])));
            FinishWarp();
            AssertMessage(message);
            Assert.Null(f.Context.Flight.FindBookmarkObject(contact.Id));
            if (rooms[toRoom].Gates.Count != 0)
            {
                var nextGate = Assert.Single(rooms[toRoom].Gates);
                Assert.NotNull(f.Context.Flight.FindBookmarkObject(nextGate.Id));
                var current = CurrentObjective();
                Assert.Equal(new[] { "GoToGate", FormattableString.Invariant($"{nextGate.Id}") }, current.Select(BlueMarshal.Text));
                Assert.Equal(true, MissionFixture.Reply(f.Call("missionTrackerMgr", "IsInActiveDungeonID", [Agent])));
                AssertUpdate(current);
                objectives.Advance(f.Context);
                Assert.DoesNotContain(f.Context.Notifications, notification => notification is MissionsUpdated);
            }
        }

        f.Missions.Act(Pilot, Agent, MissionAction.Quit, tour.Id);
        f.Relocate(tour.SystemId, tour.Position);
        tracker.Advance(f.Context);
        Assert.Null(f.Context.Flight.FindBookmarkObject(contact.Id));
        Assert.DoesNotContain(f.Context.Notifications, n => n.Name == "OnIncomingAgentMessage");
        Assert.Null(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [Agent])));
        AssertUpdate(null);

        List<object?> CurrentObjective() =>
            Assert.IsType<List<object?>>(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [Agent])));

        void AssertUpdate(List<object?>? expected)
        {
            objectives.Advance(f.Context);
            var notification = Assert.Single(f.Context.Notifications.OfType<MissionsUpdated>());
            var arguments = BlueRead.Tuple(BlueMarshal.Decode(BlueMarshal.Encode(notification.Arguments)), 1);
            var update = BlueRead.Fields(Assert.Single(Assert.IsType<List<object?>>(arguments[0])));
            Assert.Equal(Agent, update["agentID"]);
            if (expected is null)
            {
                Assert.Null(update["info"]);
            }
            else
            {
                var actual = Assert.IsType<List<object?>>(update["info"]);
                Assert.Equal(expected.Select(BlueMarshal.Text), actual.Select(BlueMarshal.Text));
            }
            f.Context.Notifications.Clear();
        }

        void FinishWarp()
        {
            bool enteredWarp = false;
            for (int elapsed = 0; elapsed < 90; elapsed++)
            {
                f.Clock.Seconds++;
                f.Context.Flight.Checkpoint();
                tracker.Advance(f.Context);
                if (enteredWarp && !f.Context.Flight.InWarp)
                {
                    return;
                }
                Assert.DoesNotContain(f.Context.Notifications, n => n.Name == "OnIncomingAgentMessage");
                enteredWarp |= f.Context.Flight.InWarp;
            }
            Assert.Fail("The ship did not finish its warp.");
        }

        void AssertMessage(long messageId)
        {
            var alert = Assert.Single(f.Context.Notifications, n => n.Name == "OnIncomingAgentMessage");
            var args = BlueRead.Tuple(BlueMarshal.Decode(BlueMarshal.Encode(alert.Arguments)), 2);
            Assert.Equal(guide, args[0]);
            Assert.Equal(new object?[] { messageId, null }, BlueRead.Tuple(args[1], 2));
            f.Context.Notifications.Clear();
        }
    }

    [Fact]
    public async Task ExplorerChainGatesPrivateProofsAndNativeHackingAcrossCheckpoint()
    {
        using MissionFixture f = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        var missions = f.Missions;
        var directory = f.Services.GetRequiredService<INpcDirectory>();
        var explorationAgent = directory.Agent(Agent)!;
        int station = explorationAgent.StationId!.Value;
        using (var catalog = new Eden.World.Catalog.CatalogDbContext(new Eden.World.Storage.WorldDatabase(f.Db.Path).CatalogPath))
        {
            var all = directory.Agents().Where(agent => agent.Type == AgentType.Career && agent.DivisionId == 26).ToArray();
            Assert.Equal(20, all.Length);
            Assert.Equal(4, all.Select(agent => agent.FactionId).Distinct().Count());
            Assert.All(all, agent => Assert.Equal(5, CareerMissionCatalog.ForAgent(catalog, agent).Count));
        }
        Dock(f, station);
        var initial = missions.Act(Pilot, Agent, MissionAction.Request).Offer!;
        var anomaly = f.Accept(initial);
        Assert.Equal(14990, anomaly.MissionId);
        Assert.Null(missions.EntryPoint(Pilot, Agent));
        var scanner = Assert.Single(missions.TrainingSites(Pilot, anomaly.SystemId));
        Assert.False(scanner.IsSignature);
        Assert.Empty(missions.TrainingSites(Pilot + 1, anomaly.SystemId));
        Assert.All(missions.Sites(anomaly.SystemId).Where(site => site.Id == anomaly.Id), site => Assert.True(site.Private));
        Recover(f, anomaly, AnomalyContainer);

        var tour = Next(f, anomaly, station, 14991);
        var objectives = BlueRead.Fields(
            MissionFixture.Reply(f.Call($"@agent:{Agent}", "GetMissionObjectiveInfo", [], new() { ["ignoreLocateCheck"] = true }))
        );
        var dungeon = BlueRead.Fields(Assert.Single(Assert.IsType<List<object?>>(objectives["dungeons"])));
        Assert.Equal(4082L, dungeon["dungeonID"]);
        var message = Assert.IsType<object?[]>(dungeon["briefingMessage"]);
        Assert.Equal(new object?[] { 115614L, 14991L }, message);
        Assert.NotNull(missions.EntryPoint(Pilot, Agent));
        Assert.Equal("TravelTo", BlueMarshal.Text(TourTracker()[0]));
        var tracker = f.Handler<MissionTrackerHandler>();
        tracker.Advance(f.Context);
        f.Context.Notifications.Clear();
        var rooms = missions.Sites(tour.SystemId).Where(site => site.Id == tour.Id).ToArray();
        Assert.Equal(5, rooms.Length);
        Assert.Equal(4, rooms.Sum(room => room.Gates.Count));
        var crate = rooms.SelectMany(room => room.Objects).Single(body => body.TypeId == 32347);
        f.Relocate(tour.SystemId, crate.Position);
        f.Context.Flight.RefreshAnomalies([crate]);
        Assert.Null(f.Context.Flight.FindTarget(crate.Id));
        var pickups = f.Services.GetRequiredService<IPilotMissionContainers>().Read(Pilot, crate.Id).Items;
        Assert.Contains(pickups, item => item is { TypeId: 30013, Quantity: 16 });
        Assert.Contains(pickups, item => item.TypeId == DataAnalyzer);
        Assert.Contains(pickups, item => item.TypeId == RelicAnalyzer);
        Assert.False(missions.VisitCareerSite(Pilot, tour.SystemId, tour.Id));
        Move(f, tour.SystemId, rooms.Single(room => room.CareerVisit is not null).Position);
        Assert.True(missions.VisitCareerSite(Pilot, tour.SystemId, tour.Id));

        var issuingStation = Assert.Single(f.Services.GetRequiredService<ISystemObjects>().Load(tour.SystemId), body => body.Id == station);
        f.Relocate(tour.SystemId, issuingStation.Position + new SpacePosition(issuingStation.Radius + 59_000, 0, 0));
        var ready = TourTracker();
        Assert.Equal("AllObjectivesComplete", BlueMarshal.Text(ready[0]));
        Assert.Equal(Agent.ToString(System.Globalization.CultureInfo.InvariantCulture), BlueMarshal.Text(ready[1]));
        tracker.Advance(f.Context);
        var notification = Assert.Single(f.Context.Notifications.OfType<MissionsUpdated>());
        var arguments = Assert.IsType<object?[]>(BlueMarshal.Decode(BlueMarshal.Encode(notification.Arguments)));
        var updates = Assert.IsType<List<object?>>(Assert.Single(arguments));
        var update = BlueRead.Fields(Assert.Single(updates));
        Assert.Equal(Agent, update["agentID"]);
        Assert.Equal("AllObjectivesComplete", BlueMarshal.Text(Assert.IsType<List<object?>>(update["info"])[0]));
        var journal = Assert.IsType<object?[]>(MissionFixture.Reply(f.Call("agentMgr", "GetMyJournalDetails", [])));
        var row = Assert.IsType<object?[]>(Assert.Single(Assert.IsType<List<object?>>(journal[0])));
        var tourBookmarks = Assert
            .IsType<List<object?>>(row[6])
            .Select(bookmark => BlueRead.Fields(Assert.IsType<BlueInstance>(bookmark).State));
        var completion = Assert.Single(tourBookmarks, bookmark => BlueMarshal.Text(bookmark["locationType"]) == "objective.destination");
        Assert.Equal((long)station, completion["itemID"]);

        var data = Next(f, tour, station, 14995);
        HackProof(f, data, DataContainer, ExplorationKind.Data);
        var relic = Next(f, data, station, 14993);
        HackProof(f, relic, RelicContainer, ExplorationKind.Relic);
        var gas = Next(f, relic, station, 14996);
        var gasSignature = Assert.Single(missions.TrainingSites(Pilot, gas.SystemId));
        Assert.True(gasSignature.IsSignature);
        Resolve(f, gasSignature);
        f.Relocate(gas.SystemId, gasSignature.Position);
        var bookmarks = f.Services.GetRequiredService<IPilotBookmarks>();
        var folder = bookmarks.AddFolder(Pilot, "Training locations", "");
        var bookmarkReply = f.Call(
            "beyonce",
            "BookmarkScanResult",
            [(long)gas.SystemId, "Resolved gas signature", "", gasSignature.TargetId, folder.Id, (long)BookmarkExpiry.Never]
        );
        var bookmarked = Assert.IsType<BookmarkCreationReply>(Assert.IsType<PilotCallResult.Success>(bookmarkReply).Reply).Bookmark;
        Assert.Equal(gasSignature.Position, bookmarked.Target.Position);
        Assert.Equal(bookmarked, bookmarks.Find(Pilot, bookmarked.Id));
        var gasRooms = missions.Sites(gas.SystemId).Where(site => site.Id == gas.Id).ToArray();
        var gate = Assert.Single(gasRooms.SelectMany(room => room.Gates));
        Assert.Equal(new MissionGateKey(32375, 1, false), gate.Access.Key);
        long ship = Move(f, gas.SystemId, gate.Position);
        Assert.Throws<InvalidDataException>(() => missions.ActivateGate(Pilot, gate.Id, gate.Destination));
        var live = LiveWorld.Find(f.Db.Path)!;
        using (var world = live.Economy.Begin(new(pilots: [Pilot])))
        {
            var key = world.Filter<OwnedItem>(item => item.OwnerId == Pilot && item.LocationId == station && item.TypeId == 32375).Single();
            key.LocationId = ship;
            key.FlagId = (int)InventoryFlag.Cargo;
            world.Commit();
        }
        Assert.Empty(missions.ActivateGate(Pilot, gate.Id, gate.Destination).Items);
        Recover(f, gas, GasContainer);
        Dock(f, station);
        var completed = missions.Act(Pilot, Agent, MissionAction.Complete, gas.Id);
        Assert.Equal(MissionState.Completed, completed.Offer!.State);
        Assert.Contains(completed.Items, item => item.Item.TypeId == 591);
        Assert.Contains(Agent, missions.CompletedCareerAgents(Pilot, new HashSet<long> { Agent }));
        Assert.Empty(missions.TrainingSites(Pilot, gas.SystemId));
        Assert.Empty(
            live.Economy.Inspect(world =>
                world
                    .Set<SavedHackingContainer>()
                    .AsEnumerable()
                    .Where(container => MissionContainerRules.IsContainer(container.Id))
                    .ToArray()
            )
        );
        await live.FlushAsync();
        f.StopResident();
        using var reopened = Eden.Server.ServerServices.Build(new(f.Db.Path), f.Clock, liveWorld: true);
        var restored = reopened.GetRequiredService<IPilotMissions>();
        Assert.Contains(Agent, restored.CompletedCareerAgents(Pilot, new HashSet<long> { Agent }));
        Assert.Throws<InvalidDataException>(() => restored.Act(Pilot, Agent, MissionAction.Request));

        List<object?> TourTracker() =>
            Assert.IsType<List<object?>>(MissionFixture.Reply(f.Call("missionTrackerMgr", "GetMissionInfoItems", [Agent])));
    }

    private static MissionOffer Next(MissionFixture f, MissionOffer previous, int station, int expected)
    {
        Dock(f, station);
        var result = f.Missions.Act(Pilot, Agent, MissionAction.Complete, previous.Id);
        var offer = Assert.IsType<MissionOffer>(result.Continuation);
        Assert.Equal(expected, offer.MissionId);
        return f.Accept(offer);
    }

    private static void HackProof(MissionFixture f, MissionOffer offer, int type, ExplorationKind kind)
    {
        var live = LiveWorld.Find(f.Db.Path)!;
        var site = Assert.Single(f.Missions.TrainingSites(Pilot, offer.SystemId));
        Assert.True(site.IsSignature);
        Assert.Equal(kind, site.Exploration);
        Assert.False(f.Services.GetRequiredService<IPilotProbeScanning>().Resolved(Pilot, site.Id, offer.SystemId, f.Clock.Now));
        var target = Assert.Single(site.Objects, body => body.TypeId == type);
        Resolve(f, site);
        f.Relocate(offer.SystemId, target.Position);
        f.Context.Flight.RefreshAnomalies(site.Objects);
        Assert.Equal(target.Id, f.Context.Flight.FindTarget(target.Id)?.Id);
        Assert.Throws<InvalidDataException>(() => f.Services.GetRequiredService<IPilotMissionContainers>().Read(Pilot, target.Id));
        long module;
        using (var action = live.Economy.Begin(new(pilots: [Pilot])))
        {
            module = action.NextItemId();
            action.Add(
                new OwnedItem
                {
                    Id = module,
                    OwnerId = Pilot,
                    LocationId = action.Pilots.Find(Pilot)!.ActiveShipId,
                    FlagId = (int)InventoryFlag.MediumSlot0,
                    TypeId = kind == ExplorationKind.Data ? DataAnalyzer : RelicAnalyzer,
                    Quantity = 1,
                    Singleton = true,
                    Online = true,
                }
            );
            action.Commit();
        }
        var hacking = f.Services.GetRequiredService<IPilotHacking>();
        var contact = hacking.Begin(Pilot, module, target.Id, new HashSet<long> { target.Id }, f.Clock.Now);
        Assert.Equal(kind, contact.Kind);
        var board = contact.Board;
        while (board.Outcome == HackingOutcome.Running)
        {
            var core = board.Tiles.Single(tile => tile.Type == HackingNode.Core);
            var tile = core.Hidden
                ? board.Tiles.First(tile => tile.Hidden && !tile.Blocked && HackingRules.Accessible(board.Tiles, tile))
                : core;
            board = hacking.Act(Pilot, new(HackingActionKind.Click, tile.Coordinate), f.Clock.Now).Current;
        }
        Assert.Equal(HackingOutcome.Won, board.Outcome);
        f.Handler<CombatAnomalyHandler>().Advance(f.Context);
        var update = Assert.Single(
            f.Context.Flight.Updates.Select(entry => entry.Command).OfType<DestinyCommand.OnSlimItemChange>(),
            change => change.Id == target.Id
        );
        var slim = Assert.IsType<BlueInstance>(BlueMarshal.Decode(BlueMarshal.Encode(update.Item)));
        var fields = BlueRead.Fields(slim.State);
        Assert.Equal(2L, fields["hackingSecurityState"]);
        Assert.Equal(Pilot, fields["ownerID"]);
        Recover(f, offer, type);
        using var remove = live.Economy.Begin(new(pilots: [Pilot]));
        remove.Remove(remove.Set<OwnedItem>().Find(module)!);
        remove.Commit();
    }

    private static void Resolve(MissionFixture f, CombatAnomaly site)
    {
        var live = LiveWorld.Find(f.Db.Path)!;
        long ship = Move(f, site.SystemId, site.Position);
        var scanning = f.Services.GetRequiredService<IPilotProbeScanning>();
        var probes = scanning.List(Pilot, site.SystemId, f.Clock.Now);
        if (probes.Count == 0)
        {
            long launcher;
            using (var action = live.Economy.Begin(new(pilots: [Pilot])))
            {
                foreach (var (skill, points) in new[] { (ProbeScanRules.AstrometricsSkill, 750), (ProbeScanRules.ScienceSkill, 8_000) })
                {
                    var row =
                        action.Set<PilotSkill>().Find(Pilot, skill)
                        ?? action.Add(new PilotSkill { PilotId = Pilot, TypeId = skill }).Entity;
                    row.Points = Math.Max(row.Points, points);
                }
                launcher = action.NextItemId();
                action.Add(
                    new OwnedItem
                    {
                        Id = launcher,
                        OwnerId = Pilot,
                        LocationId = ship,
                        FlagId = (int)InventoryFlag.HighSlot0,
                        TypeId = 17938,
                        Quantity = 1,
                        Singleton = true,
                        Online = true,
                    }
                );
                action.Add(
                    new OwnedItem
                    {
                        Id = action.NextItemId(),
                        OwnerId = Pilot,
                        LocationId = launcher,
                        FlagId = (int)InventoryFlag.HighSlot0,
                        TypeId = 30013,
                        Quantity = 8,
                    }
                );
                action.Commit();
            }
            probes = scanning.Launch(Pilot, launcher, 8, f.Clock.Now).Probes;
        }
        var placements = ProbeScanningRuleTests
            .Formation(site.Position)
            .Take(probes.Count)
            .Select((pair, index) => pair.Placement with { Id = probes[index].Id })
            .ToArray();
        var scan = scanning.Begin(Pilot, placements, f.Clock.Now);
        f.Clock.AdvanceWallTime(TimeSpan.FromTicks(scan.ReadyAt - f.Clock.Now));
        var result = Assert.Single(scanning.Complete(Pilot, scan, f.Clock.Now).Signatures, row => row.Site.Id == site.Id);
        Assert.Equal(1, result.Certainty);
        Assert.True(scanning.Resolved(Pilot, site.Id, site.SystemId, f.Clock.Now));
    }

    private static void Recover(MissionFixture f, MissionOffer offer, int type)
    {
        var target = f
            .Missions.Sites(offer.SystemId)
            .Where(site => site.Id == offer.Id)
            .SelectMany(site => site.Objects)
            .Single(body => body.TypeId == type);
        long ship = Move(f, offer.SystemId, target.Position);
        var containers = f.Services.GetRequiredService<IPilotMissionContainers>();
        var cargo = Assert.Single(containers.Read(Pilot, target.Id).Items);
        var changes = containers.Take(Pilot, ship, new([cargo.Id], target.Id, (int)InventoryFlag.Cargo, cargo.Quantity));
        Assert.Contains(changes, change => change.Item.TypeId == offer.Retrieval!.TypeId);
        Assert.True(f.Missions.Current(Pilot, Agent)!.ObjectiveComplete);
    }

    private static long Move(MissionFixture f, int system, SpacePosition at)
    {
        using var action = LiveWorld.Find(f.Db.Path)!.Economy.Begin(new(pilots: [Pilot]));
        long ship = action.Pilots.Find(Pilot)!.ActiveShipId;
        var row = action.Positions.Find(ship) ?? action.Add(new FlightPosition { ShipId = ship }).Entity;
        (row.SystemId, row.X, row.Y, row.Z) = (system, at.X, at.Y, at.Z);
        action.Commit();
        return ship;
    }

    private static void Dock(MissionFixture f, int station)
    {
        using var action = LiveWorld.Find(f.Db.Path)!.Economy.Begin(new(pilots: [Pilot]));
        var ship = action.Pilots.Find(Pilot)!.ActiveShip;
        if (ship.Position is { } position)
        {
            action.Remove(position);
        }
        ship.StationId = station;
        action.Commit();
    }
}
