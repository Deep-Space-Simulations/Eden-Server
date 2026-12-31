using Eden.Gameplay.Flight;
using Eden.Gameplay.Loot;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Loot;

public sealed partial class WreckTests
{
    [Fact]
    public void DeveloperFetchMovesVisibleWreckToSafeOffsetAndPublishesItsPosition()
    {
        using Fixture f = new();
        TestClock clock = new(s_start);
        using var scope = f.Db.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<PilotCallRouter>();
        using PilotCallContext context = CreateFetchContext(f, clock);

        var wreck = Assert.Single(context.Flight.VisibleWrecks, contact => contact.Id == f.Wreck.Id);
        SpacePosition shipPosition = context.Pilot.Position!;
        var destination = DeveloperWreckFetchRules.Destination(wreck.Position, wreck.Radius, shipPosition, context.Pilot.Flight.ShipRadius);
        context.Flight.Updates.Clear();

        Assert.Equal(PilotCallResult.None, router.Call(context, "slash", "SlashCmd", new object?[] { $"/fetch {wreck.Id}" }, _ => { }));

        Assert.Equal(destination, Assert.Single(f.Store.List(wreck.SystemId, Now), contact => contact.Id == wreck.Id).Position);
        Assert.Contains(
            context.Flight.Updates,
            update =>
                update.Command is DestinyCommand.SetBallPosition position
                && position == new DestinyCommand.SetBallPosition(wreck.Id, destination.X, destination.Y, destination.Z)
        );
    }

    [Fact]
    public void DeveloperFetchRejectsExtraArgumentsAndIgnoresNonWreckBalls()
    {
        using Fixture f = new();
        TestClock clock = new(s_start);
        using var scope = f.Db.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<PilotCallRouter>();
        using PilotCallContext context = CreateFetchContext(f, clock);
        var before = Assert.Single(f.Store.List(f.Wreck.SystemId, Now), contact => contact.Id == f.Wreck.Id);
        long objectId = f.Pilot.ShipId;

        Assert.IsType<PilotCallResult.Failure>(
            router.Call(context, "slash", "SlashCmd", new object?[] { $"/fetch {f.Wreck.Id} extra" }, _ => { })
        );
        Assert.Equal(PilotCallResult.None, router.Call(context, "slash", "SlashCmd", new object?[] { $"/fetch {objectId}" }, _ => { }));

        Assert.Equal(before.Position, Assert.Single(f.Store.List(f.Wreck.SystemId, Now), contact => contact.Id == f.Wreck.Id).Position);
    }

    private static PilotCallContext CreateFetchContext(Fixture f, TestClock clock)
    {
        var pilot = f.Pilot;
        PilotCallContext context = new(
            1000001,
            pilot.Account,
            [pilot],
            p => new(f.Db.Store, p, clock, new(), [], wrecks: f.Store),
            7,
            SignedSettings.Empty
        )
        {
            Roles = (long)PilotRole.GameMasterLow,
        };
        context.Select(pilot);
        context.Flight.Snapshot();
        return context;
    }
}
