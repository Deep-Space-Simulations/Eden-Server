using Eden.Data.World.Agents;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Mining;
using Eden.Infrastructure.Operations;
using Eden.Protocol.Exploration;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Skills;
using Eden.Protocol.Tests.Fixtures;
using Eden.World.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Agents;

public sealed class MissionRoomTransmissionTests
{
    [Theory]
    [InlineData(22074, 124755)]
    [InlineData(22077, 124756)]
    public void GasSiteUsesTheGuideMessageForTheCurrentRoom(int room, int message)
    {
        Assert.Equal(new MissionAgentMessage(3015787, message), Eden.World.Agents.ExplorerTour.Message(room));
    }

    [Fact]
    public Task KetandiaDataSiteSendsRoomMessageAfterScannerWarp() => CheckScannerWarp(ExplorationKind.Data);

    [Fact]
    public Task KetandiaRelicSiteSendsRoomMessageAfterScannerWarp() => CheckScannerWarp(ExplorationKind.Relic);

    private static async Task CheckScannerWarp(ExplorationKind kind)
    {
        bool relic = kind == ExplorationKind.Relic;
        const long pilot = MissionFixture.PilotId;
        const long ketandia = 3019446;
        const int account = 1000001;
        const int client = 42;
        using MissionFixture fixture = new(
            live: true,
            configure: catalog => PassiveCatalogFixture.LoadCareerMissions(catalog.Database.GetDbConnection().DataSource)
        );
        var agent = fixture.Services.GetRequiredService<INpcDirectory>().Agent(ketandia)!;
        fixture.Dock(agent.StationId!.Value);
        long now = fixture.Clock.Now;
        using (var state = LiveWorld.Find(fixture.Db.Path)!.Economy.Begin(new(pilots: [pilot])))
        {
            state.Add(
                new SavedMission
                {
                    PilotId = pilot,
                    AgentId = ketandia,
                    MissionId = relic ? 14995 : 14991,
                    Level = 1,
                    State = MissionState.Completed,
                    ObjectiveComplete = true,
                    OfferedAt = now - TimeSpan.TicksPerMinute,
                    AcceptedAt = now - TimeSpan.TicksPerMinute,
                    ClosedAt = now,
                    ExpiresAt = long.MaxValue,
                    DestinationStation = agent.StationId.Value,
                    SystemId = agent.SystemId!.Value,
                }
            );
            state.Commit();
        }

        var mission = fixture.Accept(fixture.Request(ketandia));
        Assert.Equal(relic ? 14993 : 14995, mission.MissionId);
        var signature = Assert.Single(fixture.Missions.TrainingSites(pilot, mission.SystemId));
        Assert.Equal(kind, signature.Exploration);
        fixture.Relocate(mission.SystemId, signature.Position + new SpacePosition(1_000_000, 0, 0));
        var scanner = fixture.Services.GetRequiredService<IPilotProbeScanning>();
        var selection = new ProbeSignatureSelection(new HashSet<long> { signature.Id }, new HashSet<string>());
        var scan = Assert.Single(scanner.ResolveForQualityAssurance(pilot, selection, now));
        Assert.Equal(1d, scan.Certainty);

        var context = fixture.Context;
        var updates = fixture.Handler<PilotUpdateCoordinator>();
        var ticks = new PilotSessionTick(
            fixture.Clock,
            updates,
            fixture.Handler<SkillHandler>(),
            fixture.Services.GetRequiredService<IAsteroidField>(),
            fixture.Services.GetRequiredService<IPilotOperationScope>(),
            anomalies: fixture.Handler<CombatAnomalyHandler>()
        );
        var notifications = new List<(string Name, IncomingMachoPacket Packet)>();
        var session = new PilotSessionOutput(
            context,
            account,
            client,
            packet =>
            {
                var decoded = IncomingMachoPacket.Read(BlueMarshal.Decode(BlueMarshal.Encode(packet)));
                if (decoded.Name == PilotSessionWire.PacketNamespace + "Notification")
                {
                    notifications.Add((BlueRead.Text(decoded.Destination()[1]), decoded));
                }
                return Task.CompletedTask;
            },
            _ => { }
        );

        updates.Enter(context);
        await ticks.AdvanceAsync(context, session, _ => { }, account, client);
        Assert.Null(MissionFixture.Reply(fixture.Call("keeper", "GetCurrentDungeonForCharacter", [])));
        notifications.Clear();
        Assert.IsType<PilotCallResult.Success>(fixture.Call("beyonce", "CmdWarpToStuff", ["scan", signature.TargetId]));

        bool warped = false;
        bool landed = false;
        for (int step = 1; step <= 90; step++)
        {
            await Advance();
            if (warped && !context.Flight.InWarp)
            {
                landed = true;
                break;
            }
            warped |= context.Flight.InWarp;
        }
        Assert.True(landed, "Expected the scanner warp to finish.");
        var dungeon = BlueRead.Tuple(MissionFixture.Reply(fixture.Call("keeper", "GetCurrentDungeonForCharacter", [])), 4);
        Assert.Equal(relic ? 4091L : 4092L, dungeon[0]);
        Assert.Equal(relic ? 22071L : 22073L, dungeon[1]);
        Assert.Contains(notifications, notification => notification.Name == "OnEnteringDungeonRoom");
        for (int step = 0; step < 15; step++)
        {
            await Advance();
        }
        var (_, transmission) = Assert.Single(notifications, notification => notification.Name == "OnIncomingTransmission");
        int sentAt = notifications.FindIndex(notification => notification.Packet == transmission);
        int roomEntry = notifications.FindIndex(notification => notification.Name == "OnEnteringDungeonRoom");
        Assert.Contains(notifications.Skip(roomEntry + 1).Take(sentAt - roomEntry - 1), frame => frame.Name == "DoDestinyUpdate");
        var service = BlueRead.Tuple(BlueMarshal.Decode(transmission.CallBytes()), 2);
        var args = Assert.IsType<object?[]>(BlueRead.Tuple(service[1], 2)[1]);
        var message = Assert.IsType<BlueInstance>(Assert.Single(args));
        Assert.Equal("utillib.KeyVal", message.Name);
        var fields = BlueRead.Fields(message.State);
        Assert.Equal(relic ? 126390L : 126391L, fields["header"]);
        Assert.Equal(relic ? 97519L : 97520L, fields["text"]);
        Assert.Equal(relic ? "2875" : "2856", BlueRead.Text(fields["icon"]));
        var (_, dialogue) = Assert.Single(notifications, notification => notification.Name == "OnIncomingAgentMessage");
        var call = BlueRead.Tuple(BlueMarshal.Decode(dialogue.CallBytes()), 2);
        var dialogueArgs = BlueRead.Tuple(BlueRead.Tuple(call[1], 2)[1], 2);
        Assert.Equal(3015787L, dialogueArgs[0]);
        Assert.Equal(new object?[] { relic ? 124404L : 124488L, null }, BlueRead.Tuple(dialogueArgs[1], 2));

        async Task Advance()
        {
            fixture.Clock.Seconds++;
            await ticks.AdvanceAsync(context, session, _ => { }, account, client);
        }
    }
}
