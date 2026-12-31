using Eden.Data.World.Information;
using Eden.Data.World.Loot;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Loot;
using Eden.Infrastructure.Registration;
using Eden.World.Catalog;
using Eden.World.Combat;
using Eden.World.Runtime;
using Eden.World.Storage;

namespace Eden.World.Loot;

[Injectable]
internal sealed class PilotDeveloperWreckStore(WorldDatabase database, TimeProvider clock) : IPilotDeveloperWrecks
{
    public void Fetch(DeveloperWreckFetchRequest request)
    {
        if (request.PilotId <= 0 || request.ShipId <= 0 || request.SystemId <= 0 || request.WreckId <= 0)
        {
            throw new InvalidDataException("Choose a valid pilot, ship, system, and wreck.");
        }

        var live = LiveWorld.Find(database.Path) ?? throw new InvalidDataException("Wreck fetch requires the resident world.");
        using var world = live.Economy.Begin(
            new(pilots: [request.PilotId], ships: [request.ShipId], resources: [new(SharedSimulationResource.Wreck, request.WreckId)])
        );
        using CatalogDbContext catalog = new(database.CatalogPath);

        var pilot = world.Pilots.Find(request.PilotId);
        if (
            pilot is null
            || pilot.ActiveShipId != request.ShipId
            || pilot.ActiveShip.Position is null
            || pilot.ActiveShip.OwnerId != request.PilotId
            || CrimewatchPersistence.System(catalog, pilot.ActiveShip) != request.SystemId
        )
        {
            throw new InvalidDataException("Use your current active ship in space.");
        }

        long now = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        var wreck = world.Set<WorldWreck>().Find(request.WreckId);
        if (wreck is null || wreck.SystemId != request.SystemId || wreck.ExpiresAt <= now)
        {
            throw new InvalidDataException("Choose an existing, unexpired wreck in your current system.");
        }
        if (
            catalog.FittingType(wreck.TypeId) is not { GroupId: WreckDefinitions.Group } wreckType
            || catalog.FittingType(pilot.ActiveShip.TypeId) is not { } shipType
        )
        {
            throw new InvalidDataException("Choose an actual ship wreck and a supported active ship.");
        }
        if (world.Filter<SavedInformationCycle>(cycle => cycle.TargetId == wreck.Id && cycle.Effect == DogmaEffect.TractorBeam).Any())
        {
            throw new InvalidDataException("Stop the active tractor beam before using /fetch.");
        }

        var destination = DeveloperWreckFetchRules.Destination(
            new(wreck.X, wreck.Y, wreck.Z),
            wreckType.Radius ?? 0,
            request.ShipPosition,
            shipType.Radius ?? 0
        );
        wreck.X = destination.X;
        wreck.Y = destination.Y;
        wreck.Z = destination.Z;
        world.Commit();
    }
}
