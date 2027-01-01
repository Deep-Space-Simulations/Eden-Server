using System.Buffers.Binary;
using Eden.Gameplay.Contracts;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Exploration;
using Eden.Gameplay.Inventory;
using Eden.Protocol.Serialization;

namespace Eden.Protocol.Docking;

internal sealed record InventoryRow(
    long Id,
    int TypeId,
    long OwnerId,
    long LocationId,
    int FlagId,
    int Quantity,
    int GroupId,
    int CategoryId,
    string CustomInfo = ""
) : BlueModel
{
    public static InventoryRow From(InventoryItem item) =>
        new(
            item.Id,
            item.TypeId,
            item.OwnerId,
            item.LocationId,
            item.FlagId,
            item.Singleton
                ? item.TypeId == CourierRules.PackageType
                    ? -CourierRules.VolumeUnits(item.Volume)
                    : item.BlueprintCopy
                        ? InventoryWireDefinitions.BlueprintCopyQuantity
                        : InventoryWireDefinitions.AssembledQuantity
                : item.Quantity,
            item.GroupId,
            item.CategoryId
        );

    public override object ToBlue() =>
        new BlueConstructor(
            "blue.DBRow",
            [
                InventoryWire.Descriptor(),
                new object?[] { Id, TypeId, OwnerId, LocationId, FlagId, Quantity, GroupId, CategoryId, CustomInfo },
            ]
        );
}

internal static class InventoryWire
{
    internal const int PackedSize = 40;

    internal static InventoryItem PresentQaVoidFilament(InventoryItem item, DockedPilot pilot, bool enabled) =>
        enabled
        && item.TypeId == VoidSpaceRules.FilamentType
        && item.OwnerId == pilot.PilotId
        && item.LocationId == pilot.ShipId
        && item.FlagId == (int)InventoryFlag.Cargo
            ? item with
            {
                GroupId = VoidSpaceRules.ActiveFilamentGroup,
            }
            : item;

    // Build 3662168 inventory header: nine physical columns plus two virtual getters.
    private static readonly (string Name, BlueColumnType Type)[] s_columns =
    [
        ("itemID", BlueColumnType.Int64),
        ("typeID", BlueColumnType.Int32),
        ("ownerID", BlueColumnType.Int32),
        ("locationID", BlueColumnType.Int64),
        ("flagID", BlueColumnType.Int16),
        ("quantity", BlueColumnType.Int32),
        ("groupID", BlueColumnType.Int32),
        ("categoryID", BlueColumnType.Int32),
        ("customInfo", BlueColumnType.String),
    ];

    internal static BlueConstructor Descriptor() => BlueRows.Descriptor(s_columns, inventoryVirtuals: true);

    internal static bool IsInventoryDescriptor(BlueRowDescriptor descriptor) =>
        descriptor.InventoryVirtuals && descriptor.Columns.SequenceEqual(s_columns);

    internal static long ReadItemId(BluePackedRow row)
    {
        if (!IsInventoryDescriptor(row.Descriptor))
        {
            throw new InvalidDataException("Expected a native inventory row.");
        }
        Span<byte> data = stackalloc byte[PackedSize];
        row.Unpack(data);
        // Carbon packs the 64-bit item ID first. Bit zero of the null bitmap belongs to that ID.
        const int NullBitmapOffset = 38;
        long id = BinaryPrimitives.ReadInt64LittleEndian(data);
        return id > 0 && (data[NullBitmapOffset] & 1) == 0 ? id : throw new InvalidDataException("Expected a positive inventory item ID.");
    }
}

internal static class InventoryStackMergeWire
{
    internal static (long SourceLocationId, InventoryStackMerge[] Operations) Read(object?[] args, Dictionary<string, object?>? keywords)
    {
        if (args is not [List<object?> rows, long source] || keywords is { Count: > 0 })
        {
            throw new InvalidDataException("Choose source stacks, destination stacks and quantities to merge.");
        }
        var operations = rows.Select(row =>
            {
                var tuple = BlueRead.Tuple(row, 3);
                return tuple is [long sourceId, long targetId, long quantity] && quantity is > 0 and <= int.MaxValue
                    ? new InventoryStackMerge(sourceId, targetId, (int)quantity)
                    : throw new InvalidDataException("Invalid stack merge operation.");
            })
            .ToArray();
        return (source, operations);
    }
}
