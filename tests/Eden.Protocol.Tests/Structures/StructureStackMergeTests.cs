using Eden.Data.World.Inventory;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Structures;
using Eden.Protocol.Docking;
using Eden.Protocol.PilotSessions;
using Eden.Protocol.Serialization;
using Eden.Protocol.Tests.PilotSessions;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Eden.Protocol.Tests.Structures.StructureTests.Fixture;

namespace Eden.Protocol.Tests.Structures;

public sealed class StructureStackMergeTests
{
    [Theory]
    [InlineData(4, 6, 24)]
    [InlineData(10, 0, 30)]
    public void NativeStructureMultiMergeMergesCorporationStacks(int amount, int expectedSourceQuantity, int expectedTargetQuantity)
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long source;
        long target;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            source = world.NextItemId();
            target = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = source,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = target,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Commit();
        }

        using CorporationTestClient client = new(f.Db, 1000001);
        var binding = Assert.IsType<PilotCallResult.Success>(client.CallService("invbroker", "GetInventoryFromId", [structure.Id, 0L]));
        var reference = Assert.IsType<BlueObjectReference>(binding.Reply.ToBlue());
        string inventory = client.Context.ResolveReference(reference.Id)!;
        object?[] args = [new List<object?> { new object?[] { source, target, (long)amount } }, structure.Id];

        Assert.Same(PilotCallResult.None, client.CallService(inventory, "MultiMerge", args));

        var items = f.Structures.Inventory(f.PilotId, structure.Id).ToDictionary(item => item.Id);
        Assert.Equal(expectedSourceQuantity, items.GetValueOrDefault(source)?.Quantity ?? 0);
        Assert.Equal(expectedTargetQuantity, items[target].Quantity);
        var changes = client.Context.Notifications.OfType<ItemChanged>().ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Contains(changes, change => change.Item.Id == target && change.Item.Quantity == expectedTargetQuantity);
        if (expectedSourceQuantity == 0)
        {
            Assert.Contains(
                changes,
                change =>
                    change.Item.Id == source && change.Item.LocationId == (long)InventoryLocation.Graveyard && change.Item.Quantity == 10
            );
        }
    }

    [Theory]
    [InlineData(4, 6, 24)]
    [InlineData(10, 0, 30)]
    public void StructureMultiMergeRoutesPersonalHangarTargetsToPersonalStackMerge(
        int amount,
        int expectedSourceQuantity,
        int expectedTargetQuantity
    )
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long source;
        long target;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            source = world.NextItemId();
            target = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = source,
                    OwnerId = f.PilotId,
                    LocationId = f.ShipId,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = target,
                    OwnerId = f.PilotId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Hangar,
                }
            );
            world.Commit();
        }
        f.Db.Services.GetRequiredService<IStationDocking>().Dock(f.PilotId, f.ShipId, structure.Id);

        using CorporationTestClient client = new(f.Db, 1000001);
        string inventory = StructureInventory(client, structure.Id);
        object?[] args = [new List<object?> { new object?[] { source, target, (long)amount } }, f.ShipId];

        Assert.Same(PilotCallResult.None, client.CallService(inventory, "MultiMerge", args));

        var personal = client.Services.GetRequiredService<IPilotInventory>();
        Assert.Equal(expectedSourceQuantity, personal.List(f.PilotId, f.ShipId).FirstOrDefault(item => item.Id == source)?.Quantity ?? 0);
        var targetItem = Assert.Single(personal.List(f.PilotId, structure.Id), item => item.Id == target);
        Assert.Equal(expectedTargetQuantity, targetItem.Quantity);
        Assert.Equal(f.PilotId, targetItem.OwnerId);
        Assert.Equal(2, client.Context.Notifications.OfType<ItemChanged>().Count());
    }

    [Theory]
    [InlineData((int)InventoryFlag.Cargo, 37843, 4, 6, 24)]
    [InlineData((int)InventoryFlag.Cargo, 37843, 10, 0, 30)]
    [InlineData(StructureRules.FuelBayFlag, 4051, 4, 6, 24)]
    [InlineData(StructureRules.FuelBayFlag, 4051, 10, 0, 30)]
    public void ShipStackMergesIntoEligibleCorporationStructureBay(
        int targetFlag,
        int typeId,
        int amount,
        int expectedSourceQuantity,
        int expectedTargetQuantity
    )
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long source;
        long target;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            source = world.NextItemId();
            target = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = source,
                    OwnerId = f.PilotId,
                    LocationId = f.ShipId,
                    TypeId = typeId,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = target,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = typeId,
                    Quantity = 20,
                    FlagId = targetFlag,
                }
            );
            world.Commit();
        }
        f.Db.Services.GetRequiredService<IStationDocking>().Dock(f.PilotId, f.ShipId, structure.Id);

        using CorporationTestClient client = new(f.Db, 1000001);
        string inventory = StructureInventory(client, structure.Id);
        object?[] args = [new List<object?> { new object?[] { source, target, (long)amount } }, f.ShipId];

        Assert.Same(PilotCallResult.None, client.CallService(inventory, "MultiMerge", args));

        var corporationTarget = Assert.Single(f.Structures.Inventory(f.PilotId, structure.Id), item => item.Id == target);
        Assert.Equal(expectedTargetQuantity, corporationTarget.Quantity);
        Assert.Equal(f.CorporationId, corporationTarget.OwnerId);
        var sourceItem = Assert.Single(client.Context.Notifications.OfType<ItemChanged>(), change => change.Item.Id == source);
        if (expectedSourceQuantity == 0)
        {
            Assert.Equal((long)InventoryLocation.Graveyard, sourceItem.Item.LocationId);
            Assert.Equal(10, sourceItem.Item.Quantity);
        }
        else
        {
            Assert.Equal(expectedSourceQuantity, sourceItem.Item.Quantity);
        }
        var targetItem = Assert.Single(client.Context.Notifications.OfType<ItemChanged>(), change => change.Item.Id == target);
        Assert.Equal(expectedTargetQuantity, targetItem.Item.Quantity);
    }

    [Fact]
    public void MixedPersonalAndCorporationTargetsRejectTheWholeStructureMerge()
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long firstSource;
        long secondSource;
        long corporationTarget;
        long personalTarget;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            firstSource = world.NextItemId();
            secondSource = world.NextItemId();
            corporationTarget = world.NextItemId();
            personalTarget = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = firstSource,
                    OwnerId = f.PilotId,
                    LocationId = f.ShipId,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = secondSource,
                    OwnerId = f.PilotId,
                    LocationId = f.ShipId,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = corporationTarget,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = personalTarget,
                    OwnerId = f.PilotId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Hangar,
                }
            );
            world.Commit();
        }
        f.Db.Services.GetRequiredService<IStationDocking>().Dock(f.PilotId, f.ShipId, structure.Id);

        using CorporationTestClient client = new(f.Db, 1000001);
        string inventory = StructureInventory(client, structure.Id);
        object?[] args =
        [
            new List<object?> { new object?[] { firstSource, corporationTarget, 5L }, new object?[] { secondSource, personalTarget, 5L } },
            f.ShipId,
        ];

        Assert.IsType<PilotCallResult.Failure>(client.CallService(inventory, "MultiMerge", args));
        Assert.Equal(
            10,
            Assert
                .Single(client.Services.GetRequiredService<IPilotInventory>().List(f.PilotId, f.ShipId), item => item.Id == firstSource)
                .Quantity
        );
        Assert.Equal(
            10,
            Assert
                .Single(client.Services.GetRequiredService<IPilotInventory>().List(f.PilotId, f.ShipId), item => item.Id == secondSource)
                .Quantity
        );
        Assert.Equal(20, Assert.Single(f.Structures.Inventory(f.PilotId, structure.Id), item => item.Id == corporationTarget).Quantity);
        Assert.Equal(
            20,
            Assert
                .Single(
                    client.Services.GetRequiredService<IPilotInventory>().List(f.PilotId, structure.Id),
                    item => item.Id == personalTarget
                )
                .Quantity
        );
    }

    [Theory]
    [InlineData((int)InventoryFlag.Cargo, 34, 20)]
    [InlineData(StructureRules.FuelBayFlag, 4051, int.MaxValue)]
    public void PersonalSourcesRespectCorporationBayEligibilityAndCapacity(int targetFlag, int typeId, int targetQuantity)
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long source;
        long target;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            source = world.NextItemId();
            target = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = source,
                    OwnerId = f.PilotId,
                    LocationId = f.ShipId,
                    TypeId = typeId,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = target,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = typeId,
                    Quantity = targetQuantity,
                    FlagId = targetFlag,
                }
            );
            world.Commit();
        }
        f.Db.Services.GetRequiredService<IStationDocking>().Dock(f.PilotId, f.ShipId, structure.Id);

        using CorporationTestClient client = new(f.Db, 1000001);
        string inventory = StructureInventory(client, structure.Id);
        object?[] args = [new List<object?> { new object?[] { source, target, 1L } }, f.ShipId];

        Assert.IsType<PilotCallResult.Failure>(client.CallService(inventory, "MultiMerge", args));
        Assert.Equal(
            10,
            Assert
                .Single(client.Services.GetRequiredService<IPilotInventory>().List(f.PilotId, f.ShipId), item => item.Id == source)
                .Quantity
        );
        Assert.Equal(targetQuantity, Assert.Single(f.Structures.Inventory(f.PilotId, structure.Id), item => item.Id == target).Quantity);
        Assert.Empty(client.Context.Notifications.OfType<ItemChanged>());
    }

    [Fact]
    public void StructureAmmoStackMergeRequiresDocking()
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long source;
        long target;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            source = world.NextItemId();
            target = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = source,
                    OwnerId = f.PilotId,
                    LocationId = f.ShipId,
                    TypeId = 37843,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = target,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 37843,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Commit();
        }

        using CorporationTestClient client = new(f.Db, 1000001);
        string inventory = StructureInventory(client, structure.Id);
        object?[] args = [new List<object?> { new object?[] { source, target, 1L } }, f.ShipId];

        Assert.IsType<PilotCallResult.Failure>(client.CallService(inventory, "MultiMerge", args));
        Assert.Equal(
            10,
            Assert
                .Single(client.Services.GetRequiredService<IPilotInventory>().List(f.PilotId, f.ShipId), item => item.Id == source)
                .Quantity
        );
        Assert.Equal(20, Assert.Single(f.Structures.Inventory(f.PilotId, structure.Id), item => item.Id == target).Quantity);
        Assert.Empty(client.Context.Notifications.OfType<ItemChanged>());
    }

    [Fact]
    public void MixedPersonalAndCorporationSourcesRejectTheWholeStructureMerge()
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long personalSource;
        long corporationSource;
        long firstTarget;
        long secondTarget;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            personalSource = world.NextItemId();
            corporationSource = world.NextItemId();
            firstTarget = world.NextItemId();
            secondTarget = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = personalSource,
                    OwnerId = f.PilotId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Hangar,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = corporationSource,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = firstTarget,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = secondTarget,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Commit();
        }
        f.Db.Services.GetRequiredService<IStationDocking>().Dock(f.PilotId, f.ShipId, structure.Id);

        using CorporationTestClient client = new(f.Db, 1000001);
        string inventory = StructureInventory(client, structure.Id);
        object?[] args =
        [
            new List<object?> { new object?[] { personalSource, firstTarget, 5L }, new object?[] { corporationSource, secondTarget, 5L } },
            structure.Id,
        ];

        Assert.IsType<PilotCallResult.Failure>(client.CallService(inventory, "MultiMerge", args));
        Assert.Equal(
            10,
            Assert
                .Single(
                    client.Services.GetRequiredService<IPilotInventory>().List(f.PilotId, structure.Id),
                    item => item.Id == personalSource
                )
                .Quantity
        );
        var items = f.Structures.Inventory(f.PilotId, structure.Id).ToDictionary(item => item.Id);
        Assert.Equal(10, items[corporationSource].Quantity);
        Assert.Equal(20, items[firstTarget].Quantity);
        Assert.Equal(20, items[secondTarget].Quantity);
        Assert.Empty(client.Context.Notifications.OfType<ItemChanged>());
    }

    [Fact]
    public void StructureMultiMergeRequiresManagementAuthorityAndCorporationOwnership()
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long source;
        long target;
        long personalItem;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            source = world.NextItemId();
            target = world.NextItemId();
            personalItem = world.NextItemId();
            world.Add(
                new OwnedItem
                {
                    Id = source,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = target,
                    OwnerId = f.CorporationId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 20,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Add(
                new OwnedItem
                {
                    Id = personalItem,
                    OwnerId = f.PilotId,
                    LocationId = structure.Id,
                    TypeId = 34,
                    Quantity = 10,
                    FlagId = (int)InventoryFlag.Cargo,
                }
            );
            world.Commit();
        }

        long nonManager = f.Db.Store.FindPilot(1000002)!.PilotId;
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin(new(pilots: [nonManager])))
        {
            world.Pilots.Find(nonManager)!.CorporationId = f.CorporationId;
            world.Commit();
        }
        var operation = new[] { new InventoryStackMerge(source, target, 5) };

        Assert.Throws<InvalidDataException>(() => f.Structures.MergeInventory(nonManager, structure.Id, structure.Id, operation));
        Assert.Throws<InvalidDataException>(() =>
            f.Structures.MergeInventory(f.PilotId, structure.Id, structure.Id, [new(personalItem, target, 5)])
        );

        var items = f.Structures.Inventory(f.PilotId, structure.Id).ToDictionary(item => item.Id);
        Assert.Equal(10, items[source].Quantity);
        Assert.Equal(20, items[target].Quantity);
    }

    [Fact]
    public void StructureMultiMergeRollsBackEarlierOperationsWhenLaterMergeFails()
    {
        using Fixture f = new(liveWorld: true);
        var structure = f.Online();
        long[] ids = new long[4];
        using (var world = LiveWorld.Find(f.Db.Path)!.Economy.Begin())
        {
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = world.NextItemId();
            }
            int[] typeIds = [34, 34, 34, 35];
            int[] quantities = [10, 20, 30, 40];
            for (int i = 0; i < ids.Length; i++)
            {
                world.Add(
                    new OwnedItem
                    {
                        Id = ids[i],
                        OwnerId = f.CorporationId,
                        LocationId = structure.Id,
                        TypeId = typeIds[i],
                        Quantity = quantities[i],
                        FlagId = (int)InventoryFlag.Cargo,
                    }
                );
            }
            world.Commit();
        }

        Assert.Throws<InvalidDataException>(() =>
            f.Structures.MergeInventory(f.PilotId, structure.Id, structure.Id, [new(ids[0], ids[1], 5), new(ids[2], ids[3], 5)])
        );

        var items = f.Structures.Inventory(f.PilotId, structure.Id).ToDictionary(item => item.Id);
        Assert.Equal(new[] { 10, 20, 30, 40 }, ids.Select(id => items[id].Quantity));
    }

    private static string StructureInventory(CorporationTestClient client, long structureId)
    {
        var binding = Assert.IsType<PilotCallResult.Success>(client.CallService("invbroker", "GetInventoryFromId", [structureId, 0L]));
        var reference = Assert.IsType<BlueObjectReference>(binding.Reply.ToBlue());
        return client.Context.ResolveReference(reference.Id)!;
    }
}
