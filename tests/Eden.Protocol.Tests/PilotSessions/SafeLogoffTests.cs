using Eden.Gameplay.Combat;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Mining;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Skills;
using Eden.Protocol.Targeting;
using Eden.World.Combat;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.PilotSessions;

public sealed class SafeLogoffTests
{
    private const long Account = 1000001;
    private const long ClientId = 42;
    private const string TimerStarted = "OnSafeLogoffTimerStarted";
    private const string Activated = "OnSafeLogoffActivated";
    private const string Aborted = "OnSafeLogoffAborted";
    private const string Localization = "UI/Inflight/SafeLogoff/";
    private static readonly SpacePosition s_position = new(400_000_000, -200_000_000, 100_000_000);

    [Fact]
    public async Task NativeCountdownRemovesTheShipAtItsDeadlineAndKeepsCharacterSelectionAvailable()
    {
        using Fixture f = new();
        var pilot = f.Pilot;
        var wing = f.World.Store.FindPilot(1000002)!;
        f.World.Store.SetPosition(wing.ShipId, s_position + new SpacePosition(10_000, 0, 0), pilot.SystemId);
        using var observer = f.Services.GetRequiredService<FlightSessionFactory>().Create(f.World.Store.FindPilot(1000002)!);
        observer.Snapshot();
        var space = f.Services.GetRequiredService<SharedSpace>();
        Assert.Contains(space.Peers(observer.Pilot), ship => ship.Pilot.ShipId == pilot.ShipId);

        long expectedDeadline = f.Clock.Now + 30 * TimeSpan.TicksPerSecond;
        var shipBinding = await f.StartBound();
        var started = Assert.Single(f.Packets, packet => IsNotification(packet, TimerStarted));
        var reply = Assert.Single(f.Packets, IsReply);
        Assert.True(f.Packets.IndexOf(reply) < f.Packets.IndexOf(started));
        Assert.Equal(expectedDeadline, Assert.IsType<long>(Assert.Single(NotificationArguments(started))));

        f.Packets.Clear();
        await f.Call(null, "SafeLogoff", [], shipBinding);
        var repeated = Assert.IsType<List<object?>>(DecodeReply(Assert.Single(f.Packets, IsReply)));
        Assert.Equal("UI/Messages/3876/SafeLogoffAlreadyInProgressBody", BlueRead.Text(Assert.Single(repeated)));
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, TimerStarted));

        f.Packets.Clear();
        f.Clock.AdvanceWallTime(TimeSpan.FromTicks(expectedDeadline - f.Clock.Now - 1));
        await f.Advance();
        Assert.True(f.Context.Selected);
        Assert.Contains(space.Peers(observer.Pilot), ship => ship.Pilot.ShipId == pilot.ShipId);
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, Activated));

        f.Clock.AdvanceWallTime(TimeSpan.FromTicks(1));
        await f.Advance();
        Assert.False(f.Context.Selected);
        Assert.Null(f.Context.ResolveReference(shipBinding));
        Assert.Empty(NotificationArguments(Assert.Single(f.Packets, packet => IsNotification(packet, Activated))));
        Assert.DoesNotContain(f.Packets, packet => packet.Name.EndsWith(".SessionChangeNotification", StringComparison.Ordinal));
        Assert.DoesNotContain(space.Peers(observer.Pilot), ship => ship.Pilot.ShipId == pilot.ShipId);
        var crimewatch = f.Services.GetRequiredService<IPilotCrimewatch>();
        Assert.DoesNotContain(crimewatch.LoggedOff(pilot.SystemId), ship => ship.Pilot.ShipId == pilot.ShipId);
        f.Clock.AdvanceWallTime(TimeSpan.FromTicks(-1));
        Assert.DoesNotContain(crimewatch.LoggedOff(pilot.SystemId), ship => ship.Pilot.ShipId == pilot.ShipId);
        Assert.DoesNotContain(space.Peers(observer.Pilot), ship => ship.Pilot.ShipId == pilot.ShipId);
        f.Clock.AdvanceWallTime(TimeSpan.FromTicks(1));

        await f.Advance();
        Assert.Single(f.Packets, packet => IsNotification(packet, Activated));
        await f.Services.GetRequiredService<LiveWorld>().FlushAsync();
        using (WorldDbContext saved = new(f.World.Path))
        {
            var location = saved.Positions.Find(pilot.ShipId)!;
            Assert.Equal(s_position, new SpacePosition(location.X, location.Y, location.Z));
        }

        await f.Call("charUnboundMgr", "SelectCharacterID", [pilot.PilotId]);
        Assert.True(f.Context.Selected);
        Assert.Equal(s_position, f.Context.Pilot.Position);
        Assert.Equal(pilot.ShipId, f.Context.Pilot.ShipId);
    }

    [Fact]
    public async Task NativeAbortClearsCountdownAndMovementCancelsARestart()
    {
        using Fixture f = new();
        string binding = await f.StartBound();
        f.Packets.Clear();
        await f.Call(null, "AbortSafeLogoff", [], binding);
        Assert.Null(DecodeReply(Assert.Single(f.Packets, IsReply)));
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, Aborted));
        f.Clock.AdvanceWallTime(TimeSpan.FromSeconds(30));
        await f.Advance();
        Assert.True(f.Context.Selected);
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, Activated));

        f.Packets.Clear();
        await f.Call(null, "SafeLogoff", [], binding);
        Assert.Empty(Assert.IsType<List<object?>>(DecodeReply(Assert.Single(f.Packets, IsReply))));
        Assert.Single(f.Packets, packet => IsNotification(packet, TimerStarted));

        f.Packets.Clear();
        await f.Call("beyonce", "CmdGotoDirection", [0d, 1d, 0d]);
        var cancelled = Assert.Single(f.Packets, packet => IsNotification(packet, Aborted));
        Assert.Equal(Localization + "AbortShipMovement", BlueRead.Text(Assert.Single(NotificationArguments(cancelled))));
        f.Clock.AdvanceWallTime(TimeSpan.FromSeconds(30));
        await f.Advance();
        Assert.True(f.Context.Selected);
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, Activated));
    }

    [Fact]
    public async Task IncomingLockThatEndsBeforeTheNextTickStillAbortsSafeLogoff()
    {
        using Fixture f = new();
        string binding = await f.StartBound();
        Assert.Single(f.Packets, packet => IsNotification(packet, TimerStarted));
        f.Packets.Clear();

        long peer = f.World.Store.FindPilot(1000002)!.ShipId;
        var locks = f.Services.GetRequiredService<SharedTargetLocks>();
        locks.Pending(peer, f.Pilot.ShipId);
        Assert.True(locks.ContainsPending(peer, f.Pilot.ShipId));
        locks.Remove(peer, f.Pilot.ShipId);
        Assert.False(locks.ContainsPending(peer, f.Pilot.ShipId));

        await f.Advance();
        var cancelled = Assert.Single(f.Packets, packet => IsNotification(packet, Aborted));
        Assert.Equal(Localization + "AbortShipTargeted", BlueRead.Text(Assert.Single(NotificationArguments(cancelled))));
        Assert.True(f.Context.Selected);

        f.Packets.Clear();
        await f.Call(null, "SafeLogoff", [], binding);
        Assert.Empty(Assert.IsType<List<object?>>(DecodeReply(Assert.Single(f.Packets, IsReply))));
        Assert.Single(f.Packets, packet => IsNotification(packet, TimerStarted));
    }

    [Fact]
    public async Task DockedPilotReceivesTheNativeConditionWithoutStartingACountdown()
    {
        using Fixture f = new(inSpace: false);
        await f.Call("ship", "SafeLogoff", []);
        var conditions = Assert.IsType<List<object?>>(DecodeReply(Assert.Single(f.Packets, IsReply)));
        Assert.Equal(Localization + "AbortShipNotInSpace", BlueRead.Text(Assert.Single(conditions)));
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, TimerStarted));
        Assert.True(f.Context.Selected);
    }

    [Fact]
    public async Task NpcAggressionAtTheDeadlinePreventsActivation()
    {
        using Fixture f = new();
        string binding = await f.StartBound();
        f.Packets.Clear();
        f.Clock.AdvanceWallTime(TimeSpan.FromSeconds(30));
        var pilot = f.Pilot;
        var live = f.Services.GetRequiredService<LiveWorld>();
        using (var state = live.Economy.Begin(new(pilots: [pilot.PilotId], systems: [pilot.SystemId])))
        {
            CrimewatchPersistence.Npc(state, pilot.PilotId, pilot.SystemId, f.Clock.Now);
            state.Commit();
        }

        await f.Advance();
        var cancelled = Assert.Single(f.Packets, packet => IsNotification(packet, Aborted));
        Assert.Equal(Localization + "AbortNpcTimer", BlueRead.Text(Assert.Single(NotificationArguments(cancelled))));
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, Activated));
        Assert.True(f.Context.Selected);

        f.Packets.Clear();
        await f.Call(null, "SafeLogoff", [], binding);
        var conditions = Assert.IsType<List<object?>>(DecodeReply(Assert.Single(f.Packets, IsReply)));
        Assert.Equal(Localization + "ConditionPveTimer", BlueRead.Text(Assert.Single(conditions)));
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, TimerStarted));
    }

    [Fact]
    public async Task DisconnectBeforeCompletionRetainsTheShipForNormalLogoff()
    {
        using Fixture f = new();
        await f.StartBound();
        f.Clock.AdvanceWallTime(TimeSpan.FromSeconds(10));
        f.Disconnect();

        var crimewatch = f.Services.GetRequiredService<IPilotCrimewatch>();
        var retained = Assert.Single(crimewatch.LoggedOff(f.Pilot.SystemId), ship => ship.Pilot.ShipId == f.Pilot.ShipId);
        Assert.Equal(f.Clock.Now + CrimewatchRules.NormalLogoffDuration.Ticks, retained.ExpiresAt);
        Assert.DoesNotContain(f.Packets, packet => IsNotification(packet, Activated));
    }

    [Fact]
    public async Task NormalLogoffWarpsTheShipAwayAndReselectionReturnsToTheSavedPoint()
    {
        using Fixture f = new();
        var departure = f.Pilot.Position!;
        await f.Call("userSvc", "UserLogOffCharacter", []);
        Assert.False(f.Context.Selected);

        f.Clock.Seconds += (int)CrimewatchRules.NormalLogoffDuration.TotalSeconds;
        await f.Call("charUnboundMgr", "SelectCharacterID", [f.Pilot.PilotId]);
        Assert.NotEqual(departure, f.Context.Pilot.Position);

        for (int step = 0; step < 90; step++)
        {
            f.Clock.Seconds++;
            await f.Advance();
            if (f.Context.Pilot.Position == departure && !f.Context.Flight.InWarp)
            {
                break;
            }
        }

        Assert.Equal(departure, f.Context.Pilot.Position);
        var updates = f
            .Packets.Where(packet => IsNotification(packet, "DoDestinyUpdate"))
            .SelectMany(packet => Assert.IsType<List<object?>>(NotificationArguments(packet)[0]))
            .Select(update => BlueRead.Tuple(BlueRead.Tuple(update, 2)[1], 2))
            .ToArray();
        Assert.Contains(updates, update => BlueRead.Text(update[0]) == "WarpTo");
        Assert.Contains(
            updates,
            update =>
                BlueRead.Text(update[0]) == "OnSpecialFX"
                && BlueRead.Tuple(update[1], 9) is [long id, _, _, _, _, var effect, _, false, _]
                && id == f.Pilot.ShipId
                && BlueRead.Text(effect) == "effects.Warping"
        );
    }

    private static void SetAggression(Fixture f, int npcSeconds, int pvpSeconds)
    {
        var pilot = f.Pilot;
        var live = f.Services.GetRequiredService<LiveWorld>();
        using var action = live.Economy.Begin(new(pilots: [pilot.PilotId], systems: [pilot.SystemId]));
        var state = CrimewatchPersistence.State(action, pilot.PilotId);
        state.SystemId = pilot.SystemId;
        state.NpcUntil = f.Clock.Now + npcSeconds * TimeSpan.TicksPerSecond;
        state.PvpUntil = f.Clock.Now + pvpSeconds * TimeSpan.TicksPerSecond;
        action.Commit();
    }

    [Theory]
    [InlineData(45, 0)]
    [InlineData(0, 65)]
    [InlineData(45, 65)]
    [InlineData(65, 45)]
    public void EmergencyWarpWaitsForLastCombatTimer(int npcSeconds, int pvpSeconds)
    {
        using Fixture f = new();
        SetAggression(f, npcSeconds, pvpSeconds);
        f.Disconnect();
        var ticks = f.Services.GetRequiredService<IEmergencyWarpTicks>();
        var store = f.Services.GetRequiredService<IPilotCrimewatch>();
        f.Clock.Seconds += Math.Max(npcSeconds, pvpSeconds) - 1;
        ticks.Advance();
        var waiting = Assert.Single(store.LoggedOff(f.Pilot.SystemId));
        Assert.Null(waiting.EmergencyWarp);
        Assert.Equal(f.Pilot.Position, waiting.Pilot.Position);
        Assert.Equal(f.Pilot.Position, f.World.Store.FindPilot(Account)!.Position);
        f.Clock.Seconds++;
        ticks.Advance();
        Assert.Equal(f.Clock.Now, Assert.Single(store.LoggedOff(f.Pilot.SystemId)).EmergencyWarp!.StartedAt);
        f.Clock.Seconds += 8;
        ticks.Advance();
        var current = f.World.Store.FindPilot(Account)!.Position!;
        Assert.InRange(current.DistanceTo(f.Pilot.Position!), 1, EmergencyWarpCourse.EscapeDistance - 1);
        Assert.Equal(f.Pilot.Position, store.Connect(f.Pilot.PilotId)!.ReturnPoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenewedAggressionDelaysEscapeAndEarlyReconnectCancelsIt(bool advanceBeforeReconnect)
    {
        using Fixture f = new();
        SetAggression(f, 15, 0);
        f.Disconnect();
        var ticks = f.Services.GetRequiredService<IEmergencyWarpTicks>();
        var store = f.Services.GetRequiredService<IPilotCrimewatch>();
        Assert.Null(Assert.Single(store.LoggedOff(f.Pilot.SystemId)).EmergencyWarp);
        f.Clock.Seconds += 10;
        SetAggression(f, 5, 90);
        f.Clock.Seconds += 20;
        Assert.Null(Assert.Single(store.LoggedOff(f.Pilot.SystemId)).EmergencyWarp);
        if (advanceBeforeReconnect)
        {
            ticks.Advance();
        }
        var resume = store.Connect(f.Pilot.PilotId)!;
        Assert.Equal(f.Pilot.Position, resume.Position);
        Assert.Null(resume.ReturnPoint);
        Assert.True(store.Read(f.Pilot.PilotId, f.Pilot.SystemId).Timers.Pvp.Running(f.Clock.Now));
        f.Clock.Seconds += 120;
        ticks.Advance();
        Assert.Equal(f.Pilot.Position, f.World.Store.FindPilot(Account)!.Position);
        Assert.Null(store.Connect(f.Pilot.PilotId));
    }

    [Fact]
    public void ReconnectingBeforeDeparturePreservesTheLatestPositionInTheSameSystem()
    {
        using Fixture f = new();
        SetAggression(f, 15, 0);
        f.Disconnect();
        f.Clock.Seconds += 5;
        var moved = f.Pilot.Position! + new SpacePosition(10_000, 0, 0);
        f.World.Store.SetPosition(f.Pilot.ShipId, moved, f.Pilot.SystemId);
        var store = f.Services.GetRequiredService<IPilotCrimewatch>();
        var resume = Assert.IsType<EmergencyWarpResume>(store.Connect(f.Pilot.PilotId));
        Assert.Equal(moved, resume.Position);
        Assert.Null(resume.ReturnPoint);
        f.Clock.Seconds += 60;
        f.Services.GetRequiredService<IEmergencyWarpTicks>().Advance();
        Assert.Equal(moved, f.World.Store.FindPilot(Account)!.Position);
        Assert.Null(store.Connect(f.Pilot.PilotId));
    }

    [Fact]
    public void TransportDisconnectAdvancesTheOutboundWarpWhileThePilotIsOffline()
    {
        using Fixture f = new();
        var departure = f.Pilot.Position!;
        f.Disconnect();

        var departures = f.Services.GetRequiredService<IEmergencyWarpTicks>();
        f.Clock.Seconds += 8;
        departures.Advance();
        var midWarp = f.World.Store.FindPilot(Account)!.Position!;
        Assert.InRange(midWarp.DistanceTo(departure), 1, EmergencyWarpCourse.EscapeDistance - 1);
        var retained = Assert.Single(f.Services.GetRequiredService<IPilotCrimewatch>().LoggedOff(f.Pilot.SystemId));
        Assert.NotNull(retained.EmergencyWarp);
        Assert.Equal(midWarp, retained.Pilot.Position);

        f.Clock.Seconds += (int)CrimewatchRules.NormalLogoffDuration.TotalSeconds - 8;
        departures.Advance();
        var safePoint = f.World.Store.FindPilot(Account)!.Position!;
        Assert.Equal(EmergencyWarpCourse.EscapeDistance, safePoint.DistanceTo(departure), 1);
        Assert.Empty(f.Services.GetRequiredService<IPilotCrimewatch>().LoggedOff(f.Pilot.SystemId));
    }

    private static bool IsReply(BlueInstance packet) => packet.Name.EndsWith(".CallRsp", StringComparison.Ordinal);

    private static byte[] ReplyBytes(BlueInstance packet) => BlueRead.Bytes(BlueRead.Tuple(BlueRead.Tuple(packet.State, 14)[4], 1)[0]);

    private static object? DecodeReply(BlueInstance packet) => BlueMarshal.Decode(ReplyBytes(packet));

    private static bool IsNotification(BlueInstance packet, string eventName) =>
        packet.Name.EndsWith(".Notification", StringComparison.Ordinal)
        && BlueRead.Text(BlueRead.Tuple(Assert.IsType<BlueInstance>(BlueRead.Tuple(packet.State, 14)[2]).State, 4)[1]) == eventName;

    private static object?[] NotificationArguments(BlueInstance packet)
    {
        var payload = BlueRead.Tuple(BlueRead.Tuple(BlueRead.Tuple(packet.State, 14)[4], 1)[0], 2);
        var service = BlueRead.Tuple(BlueMarshal.Decode(BlueRead.Bytes(payload[1])), 2);
        return Assert.IsType<object?[]>(BlueRead.Tuple(service[1], 2)[1]);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly IServiceScope _scope;
        private readonly PilotSessionCalls _calls;
        private readonly PilotSessionOutput _output;
        private readonly PilotSessionTick _tick;
        private bool _disconnected;
        public TestClock Clock { get; } = new(new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero));
        public TestWorld World { get; }
        public DockedPilot Pilot { get; }
        public IServiceProvider Services => _scope.ServiceProvider;
        public PilotCallContext Context { get; }
        public List<BlueInstance> Packets { get; } = [];

        public Fixture(bool inSpace = true)
        {
            World = new(clock: Clock, liveWorld: true);
            _scope = World.Services.CreateScope();
            if (inSpace)
            {
                World.Store.SetPosition(World.Store.FindPilot(Account)!.ShipId, s_position);
            }
            Pilot = World.Store.FindPilot(Account)!;
            var flights = Services.GetRequiredService<FlightSessionFactory>();
            Context = new(Account, Pilot.Account, [Pilot], flights.Create, ClientId, SignedSettings.Empty);
            Context.Select(Pilot);
            var updates = Services.GetRequiredService<PilotUpdateCoordinator>();
            var safeLogoff = Services.GetRequiredService<SafeLogoffHandler>();
            var skills = Services.GetRequiredService<SkillHandler>();
            updates.Enter(Context);
            if (inSpace)
            {
                Context.Flight.Snapshot();
            }
            _output = new(Context, Account, ClientId, Write, _ => { });
            _calls = new(
                Context,
                _output,
                Services.GetRequiredService<PilotCallRouter>(),
                updates,
                skills,
                Clock,
                _ => { },
                Account,
                ClientId,
                safeLogoff: safeLogoff
            );
            _tick = new(
                Clock,
                updates,
                skills,
                Services.GetRequiredService<IAsteroidField>(),
                safeLogoff: safeLogoff,
                pilots: Services.GetRequiredService<IPilotLookup>()
            );
        }

        public async Task<string> StartBound()
        {
            await Call(
                "ship",
                "MachoBindObject",
                [new object?[] { (long)Pilot.SystemId, 5L }, new object?[] { "SafeLogoff", Array.Empty<object?>(), null }]
            );
            var binding = Context.Reference("ship", PilotBindingLifetime.Location);
            // BlueObjectReference writes an outbound-only substructure. Compare the encoded native tuple.
            Assert.Equal(BlueMarshal.Encode(new object?[] { binding, new List<object?>() }), ReplyBytes(Assert.Single(Packets, IsReply)));
            return binding.Id;
        }

        public Task Call(string? service, string method, object?[] args, string? binding = null) =>
            _calls.ProcessAsync(PilotServicesTests.Request(service, method, args, binding));

        public Task Advance() => _tick.AdvanceAsync(Context, _output, _ => { }, Account, ClientId);

        private Task Write(object? value)
        {
            Packets.Add(Assert.IsType<BlueInstance>(value));
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            Disconnect();
            _scope.Dispose();
            World.Dispose();
        }

        public void Disconnect()
        {
            if (!_disconnected)
            {
                _disconnected = true;
                Context.Dispose();
            }
        }
    }
}
