using Eden.Data.World.Inventory;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Ships;
using Eden.Infrastructure.Diagnostics;
using Eden.World.FactionWarfare;
using Eden.World.Runtime.Economy;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerHauler
{
    private void AttemptShipReplacement()
    {
        using var phase = SessionPerformance.Phase("traffic.shipReplacement");
        if (_operation.World is EconomyTransaction world)
        {
            long now = Now;
            if (TryResumeWorkAfterPvpLoss(world, now))
            {
                return;
            }
            var result = ammunitionSupply.ReplaceShip(
                world,
                _operation.Catalog,
                Pilot,
                CapsuleerCareer.Hauling,
                now,
                Work.ReplacementOrderDeadline,
                Work.ReplacementOrderIds,
                hubShopping: Work.Journey is { Kind: TrafficJourneyKind.ReplacementShopping } trip
                    && trip.DestinationStationId == Pilot.StationId
            );
            _operation.MarketChanged |= result.MarketChanged;
            _work = Work with { ReplacementOrderDeadline = result.OrderDeadline, ReplacementOrderIds = result.OrderIds };
            if (result.Boarded)
            {
                _pilot = ReadPilot(world, CapsuleerCommunityStore.MinerAccountId);
                ResetTradeHull();
                return;
            }
            if (result.OrderDeadline is not long deadline || deadline <= now)
            {
                if (result.OrderIds is not { Length: > 0 })
                {
                    _work = Work with { ReplacementOrderDeadline = null };
                    if (TryResumeWorkAfterPvpLoss(world, now) || TryTravelToReplacementHub(world))
                    {
                        return;
                    }
                }
                Wait(
                    "Waiting for an affordable replacement in stock.",
                    database.Settings.Capsuleers.CareerRoutine.ReplacementStockRetrySeconds
                );
                return;
            }
        }
        Wait("Waiting for a replacement ship.");
    }

    private bool TryTravelToReplacementHub(EconomyTransaction world)
    {
        var avoided = (Work.Routine?.Threats ?? [])
            .Where(threat => threat.ExpiresAt > Work.ActiveTicks)
            .Select(threat => threat.SystemId)
            .ToHashSet();
        if (ammunitionSupply.FindReplacementHub(world, _operation.Catalog, Pilot, CapsuleerCareer.Hauling, avoided) is not { } route)
        {
            return false;
        }
        StartReplacementTravel(route);
        return true;
    }

    private void StartReplacementTravel(CapsuleerTrafficRoute route)
    {
        _route = route;
        _work = Work with
        {
            Journey = new(
                TrafficJourneyKind.ReplacementShopping,
                Pilot.StationId,
                route.SourceStationId,
                route.DestinationStationId,
                route.Systems,
                Work.DwellSequence
            ),
            RouteIndex = 0,
            RouteDirection = 1,
            Retreating = false,
            Resupply = null,
            TrafficLane = null,
            ReplacementOrderDeadline = null,
            ReplacementOrderIds = null,
            WaitingReason = null,
        };
        LaunchActivity();
        BeginTravel();
    }

    private bool TryResumeWorkAfterPvpLoss(EconomyTransaction world, long now)
    {
        if (!CapsuleerIndustry.RequiresEarnedPvp(world) || Work.ReplacementOrderDeadline is not null || Pilot.InStructure)
        {
            return false;
        }
        if (ParkedWorkShipAfterPvpLoss(world) is not { } owned)
        {
            var state = CapsuleerCorporations.Organization(world, pilotId);
            return CapsuleerIndustry.RecoveringPvp(world, state)
                && state.PvpPacing?.LatestLossAt is long loss
                && world.ActiveTicks - loss >= TimeSpan.FromMinutes(30).Ticks
                && (state.EarnedPvpShipId is not long lost || world.Ships.Find(lost) is null)
                && TryRecoverParkedHull(world, now);
        }
        if (owned.StationId != Pilot.StationId)
        {
            if (PvpLossRefuge() is not { } refuge)
            {
                return false;
            }
            StartReplacementTravel(new(Pilot.StationId, refuge.SourceStationId, refuge.Systems.Reverse().ToArray()));
            return true;
        }
        ResumeParkedShip(world, owned, now);
        return true;
    }

    private void ResumeParkedShip(EconomyTransaction world, Ship owned, long now)
    {
        var previous = Pilot;
        var catalog = _operation.Catalog;
        CapsuleerWorkHulls.Board(world, catalog, previous, owned, now);
        var organization = CapsuleerCorporations.Organization(world, pilotId);
        CapsuleerCorporations.SaveOrganization(world, pilotId, organization with { EarnedPvpShipId = null, PvpWorkShipId = null });
        _pilot = ReadPilot(world, CapsuleerCommunityStore.MinerAccountId);
        ResetTradeHull();
        if (
            CapsuleerCareerTraining.Profession(catalog, Pilot.ShipTypeId, (HullClass)Pilot.ShipGroupId) == CapsuleerProfession.Mining
            && CapsuleerWorkHulls.CanFly(world, catalog, pilotId, owned, CapsuleerProfession.Mining, now)
        )
        {
            CapsuleerWorkHandoff.ToMining(_operation, world, previous, owned, Work.ActiveTicks);
        }
    }

    private bool TryRecoverParkedHull(EconomyTransaction world, long now)
    {
        var catalog = _operation.Catalog;
        var avoided = PvpShoppingThreats();
        var pilot = world.Pilots.Find(pilotId)!;
        var policy = world.Settings.Capsuleers;
        var candidates = world
            .Filter<Ship>(s => s.OwnerId == pilotId)
            .AsEnumerable()
            .Where(s => s.Id != Pilot.ShipId && s.Position is null && s.StructureId is null && s.StoredInId is null)
            .OrderByDescending(s => s.StationId == Pilot.StationId)
            .ThenBy(s => s.Id);
        foreach (var ship in candidates)
        {
            if (
                catalog.FindStation(ship.StationId) is not { } station
                || !policy.CanWorkAtStation(catalog.Definitions, station.Id)
                || !MilitiaEnlistmentStore.CanUseDocking(world, pilot, station.SolarSystemId, capsule: false)
                || !CapsuleerWorkHulls.CanBoardCombatHull(world, catalog, pilotId, ship)
            )
            {
                continue;
            }
            if (station.Id != Pilot.StationId)
            {
                var refuge = CapsuleerTrafficRoutes.CapsuleToRefuge(
                    catalog,
                    Pilot.SystemId,
                    station.Id,
                    station.SolarSystemId,
                    avoided,
                    (ulong)pilotId
                );
                if (refuge is null)
                {
                    continue;
                }
                StartReplacementTravel(new(Pilot.StationId, station.Id, refuge.Systems.Reverse().ToArray()));
                return true;
            }
            ResumeParkedShip(world, ship, now);
            return true;
        }
        return false;
    }

    private CapsuleerTrafficRoute? PvpLossRefuge()
    {
        var catalog = _operation.Catalog;
        if (
            !CapsuleerIndustry.RequiresEarnedPvp(_operation.World)
            || ParkedWorkShipAfterPvpLoss(_operation.World) is not { } owned
            || catalog.FindStation(owned.StationId) is not { } station
            || !database.Settings.Capsuleers.CanWork(catalog.Definitions, station.SolarSystemId)
            || !MilitiaEnlistmentStore.CanUseDocking(
                _operation.World,
                _operation.World.Pilots.Find(pilotId)!,
                station.SolarSystemId,
                Pilot.ShipGroupId
            )
        )
        {
            return null;
        }
        if (station.SolarSystemId == Pilot.SystemId)
        {
            return new(station.Id, station.Id, [Pilot.SystemId]);
        }
        return CapsuleerTrafficRoutes.CapsuleToRefuge(
            catalog,
            Pilot.SystemId,
            station.Id,
            station.SolarSystemId,
            PvpShoppingThreats(),
            (ulong)pilotId
        );
    }

    private Ship? ParkedWorkShipAfterPvpLoss(WorldAction world)
    {
        var organization = CapsuleerCorporations.Organization(world, pilotId);
        return
            organization is { EarnedPvpShipId: long lostShip, PvpWorkShipId: long workShip }
            && world.Ships.Find(lostShip) is null
            && world.Ships.Find(workShip) is { Position: null, StoredInId: null, StructureId: null } owned
            && owned.OwnerId == pilotId
            ? owned
            : null;
    }

    private void ResetTradeHull()
    {
        _navigation = new NavigationState();
        _route = CapsuleerTrafficFlight.Route(Founder, _operation.Catalog);
        _operation.TravelChanged = true;
        _work = Work with
        {
            ShipId = Pilot.ShipId,
            Navigation = _navigation.Capture(),
            Journey = null,
            Retreating = false,
            TargetId = 0,
            DueTicks = 0,
            DueStamp = 0,
            WaitingReason = null,
            Resupply = null,
        };
    }
}
