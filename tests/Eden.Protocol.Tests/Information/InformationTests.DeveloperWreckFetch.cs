using Eden.Data.World.Loot;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Information;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Loot;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Eden.Protocol.Tests.Persistence.PassiveFittingTests.Fixture;

namespace Eden.Protocol.Tests.Information;

public sealed partial class InformationTests
{
    [Fact]
    public void DeveloperFetchRejectsWreckWithActiveTractorCycle()
    {
        using Fixture f = Prepare();
        long module = f.Fit(24348);
        Space(f);
        long wreck = Wreck(f, 10_000);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var activation = Store(f).Begin(f.PilotId, module, DogmaEffect.TractorBeam, wreck, new HashSet<long> { wreck }, f.Clock.Now);
        var before = live.Tractors.Position(wreck);
        var pilot = f.Db.Store.FindPilot(1000001)!;
        var fetch = f.Db.Services.GetRequiredService<IPilotDeveloperWrecks>();

        Assert.Throws<InvalidDataException>(() =>
        {
            fetch.Fetch(new(f.PilotId, f.ShipId, pilot.SystemId, wreck, pilot.Position!));
        });

        Assert.Equal(before, live.Tractors.Position(wreck));
        Assert.Equal(
            before,
            Assert
                .Single(f.Db.Services.GetRequiredService<IWrecks>().List(pilot.SystemId, f.Clock.Now), contact => contact.Id == wreck)
                .Position
        );
    }

    [Fact]
    public void DeveloperFetchProjectsStoppedResidentTractorPositionBeforeMovingWreck()
    {
        using Fixture f = Prepare();
        long module = f.Fit(24348);
        Space(f);
        long wreck = Wreck(f, 10_000);
        using LiveWorld live = new(new(f.Db.Path), f.Clock, _ => { });
        var activation = Store(f).Begin(f.PilotId, module, DogmaEffect.TractorBeam, wreck, new HashSet<long> { wreck }, f.Clock.Now);
        f.Clock.Seconds += 2;
        Store(f).AdvanceTractor(activation.Cycle, f.Clock.Now);
        SpacePosition tractored = live.Tractors.Position(wreck)!;
        Store(f).Stop(f.PilotId, module, activation.Cycle.ReadyAt);
        Assert.Equal(tractored, live.Tractors.Position(wreck));

        var pilot = f.Db.Store.FindPilot(1000001)!;
        var wrecks = f.Db.Services.GetRequiredService<IWrecks>();
        var contact = Assert.Single(wrecks.List(pilot.SystemId, f.Clock.Now), item => item.Id == wreck);
        var destination = DeveloperWreckFetchRules.Destination(contact.Position, contact.Radius, pilot.Position!, pilot.Flight.ShipRadius);

        f.Db.Services.GetRequiredService<IPilotDeveloperWrecks>().Fetch(new(f.PilotId, f.ShipId, pilot.SystemId, wreck, pilot.Position!));

        Assert.Null(live.Tractors.Position(wreck));
        Assert.Equal(destination, Assert.Single(wrecks.List(pilot.SystemId, f.Clock.Now), item => item.Id == wreck).Position);
        using WorldDbContext saved = new(f.Db.Path);
        var savedWreck = saved.Set<WorldWreck>().Find(wreck)!;
        Assert.Equal(destination, new SpacePosition(savedWreck.X, savedWreck.Y, savedWreck.Z));
    }
}
