using Eden.Data.World.Combat;
using Eden.Data.World.Fittings;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Flight;
using Eden.Protocol.Docking;
using Eden.Protocol.Flight;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Tests.Structures;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Docking;

public sealed class DockingResourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StationDockRestoresOnlyShieldAndCapacitorImmediatelyAndAfterUndock(bool resident)
    {
        TestClock clock = new();
        using TestWorld db = new(clock: clock);
        var pilot = db.Store.FindPilot(1000001)!;
        db.Store.SetPosition(pilot.ShipId, pilot.Home.Position + new SpacePosition(1_000_000, 0, 0), pilot.SystemId);
        Deplete(db, pilot.ShipId, clock.Now);
        using var live = resident ? new LiveWorld(new(db.Path), clock, _ => { }) : null;
        using var system = live?.UseSystem(pilot.SystemId);
        using var scope = db.Services.CreateScope();
        var dogma = scope.ServiceProvider.GetRequiredService<ShipDogmaBuilder>();
        var health = scope.ServiceProvider.GetRequiredService<IPilotHealth>();
        Assert.Throws<InvalidDataException>(() => db.Store.Dock(pilot.PilotId, pilot.ShipId, pilot.StationId));
        Verify(dogma, pilot, full: false);
        db.Store.SetPosition(pilot.ShipId, pilot.Home.Position, pilot.SystemId);
        using var flight = scope.ServiceProvider.GetRequiredService<FlightSessionFactory>().Create(db.Store.FindPilot(1000001)!);
        flight.Snapshot();
        Assert.Equal(25, health.Read(pilot.PilotId, clock.Now).Remaining.Shield);
        Assert.Same(PilotCallResult.Unsupported, flight.CallWire("beyonce", "CmdDock", [(long)pilot.StationId, pilot.ShipId + 1]));
        Verify(dogma, flight.Pilot, full: false);
        Assert.Null(flight.CallWire("beyonce", "CmdDock", [(long)pilot.StationId, pilot.ShipId]));
        Assert.Null(flight.Pilot.Position);
        Verify(dogma, flight.Pilot, full: true);
        Assert.Null(flight.CallWire("ship", "Undock", [pilot.ShipId]));
        flight.Snapshot();
        Verify(dogma, flight.Pilot, full: true);
        Assert.Equal(pilot.Hull.Shield, health.Read(pilot.PilotId, clock.Now).Remaining.Shield);
        if (live is not null)
        {
            await live.FlushAsync();
        }
        using WorldDbContext saved = new(db.Path);
        var state = saved.Set<ShipHealthState>().Find(pilot.ShipId)!;
        Assert.Equal(pilot.Hull.Shield, state.ShieldCharge);
        Assert.Equal(pilot.Hull.Capacitor, saved.Set<ShipEnergy>().Find(pilot.ShipId)!.Charge);
        Assert.Equal(10, state.ArmorDamage);
        Assert.Equal(20, state.StructureDamage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StructureDockRestoresChargesWithoutRepairingArmorOrHull(bool resident)
    {
        using StructureTests.Fixture fixture = new();
        var structure = fixture.Online();
        Deplete(fixture.Db, fixture.ShipId, fixture.Clock.Now);
        using var live = resident ? new LiveWorld(new(fixture.Db.Path), fixture.Clock, _ => { }) : null;
        using var scope = fixture.Db.Services.CreateScope();
        var docking = scope.ServiceProvider.GetRequiredService<IStationDocking>();
        var pilot = docking.Dock(fixture.PilotId, fixture.ShipId, structure.Id);
        Assert.True(pilot.InStructure);
        Verify(scope.ServiceProvider.GetRequiredService<ShipDogmaBuilder>(), pilot, full: true);
    }

    private static void Deplete(TestWorld db, long ship, long now)
    {
        using WorldDbContext world = new(db.Path);
        world.Add(
            new ShipHealthState
            {
                ShipId = ship,
                ShieldCharge = 25,
                ArmorDamage = 10,
                StructureDamage = 20,
                UpdatedAt = now,
            }
        );
        world.Add(
            new ShipEnergy
            {
                ShipId = ship,
                Charge = 9,
                UpdatedAt = now,
            }
        );
        world.SaveChanges();
    }

    private static void Verify(ShipDogmaBuilder dogma, DockedPilot pilot, bool full)
    {
        var attributes = dogma.PrimeShip(pilot).Attributes;
        Assert.Equal(full ? attributes[DogmaAttributeId.ShieldCapacity] : 25, attributes[DogmaAttributeId.ShieldCharge]);
        Assert.Equal(full ? attributes[DogmaAttributeId.CapacitorCapacity] : 9, attributes[DogmaAttributeId.CapacitorCharge]);
        Assert.Equal(10, attributes[DogmaAttributeId.ArmorDamage]);
        Assert.Equal(20, attributes[DogmaAttributeId.Damage]);
    }
}
