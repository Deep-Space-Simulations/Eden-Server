using System.Text.Json;
using Eden.Data.World.Combat;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Runtime.Economy;

internal sealed partial class ResidentEconomy
{
    private sealed record EmergencyWarpRow(
        long PilotId,
        long ShipId,
        int SystemId,
        long StartedAt,
        bool Departing,
        double OriginX,
        double OriginY,
        double OriginZ,
        double DestinationX,
        double DestinationY,
        double DestinationZ,
        double WarpSpeed,
        double ExitSpeed
    );

    private void RegisterEmergencyWarp() =>
        Register(
            new EconomyTable<SavedEmergencyWarp, EmergencyWarpRow>(
                "WorldEmergencyWarp",
                row => new(row.PilotId),
                row =>
                    new(
                        row.PilotId,
                        row.ShipId,
                        row.SystemId,
                        row.StartedAt,
                        row.Departing,
                        row.OriginX,
                        row.OriginY,
                        row.OriginZ,
                        row.DestinationX,
                        row.DestinationY,
                        row.DestinationZ,
                        row.WarpSpeed,
                        row.ExitSpeed
                    ),
                row =>
                    new()
                    {
                        PilotId = row.PilotId,
                        ShipId = row.ShipId,
                        SystemId = row.SystemId,
                        StartedAt = row.StartedAt,
                        Departing = row.Departing,
                        OriginX = row.OriginX,
                        OriginY = row.OriginY,
                        OriginZ = row.OriginZ,
                        DestinationX = row.DestinationX,
                        DestinationY = row.DestinationY,
                        DestinationZ = row.DestinationZ,
                        WarpSpeed = row.WarpSpeed,
                        ExitSpeed = row.ExitSpeed,
                    },
                ProjectEmergencyWarp,
                "PilotId,ShipId,SystemId,StartedAt,Departing,OriginX,OriginY,OriginZ,"
                    + "DestinationX,DestinationY,DestinationZ,WarpSpeed,ExitSpeed",
                r =>
                    new(
                        r.GetInt64(1),
                        r.GetInt64(2),
                        r.GetInt32(3),
                        r.GetInt64(4),
                        r.GetBoolean(5),
                        r.GetDouble(6),
                        r.GetDouble(7),
                        r.GetDouble(8),
                        r.GetDouble(9),
                        r.GetDouble(10),
                        r.GetDouble(11),
                        r.GetDouble(12),
                        r.GetDouble(13)
                    ),
                row => new(row.PilotId),
                indexes: [new("Departing", row => row.Departing)],
                primaryColumn: "PilotId"
            )
        );

    private static void ProjectEmergencyWarp(WorldDbContext world, IReadOnlyList<EconomyChange<EmergencyWarpRow>> changes)
    {
        foreach (var batch in changes.Chunk(ProjectionBatchSize))
        {
            string removed = JsonSerializer.Serialize(batch.Where(change => change.Value is null).Select(change => change.Key));
            string rows = JsonSerializer.Serialize(batch.Select(change => change.Value).OfType<EmergencyWarpRow>());
            world.Database.ExecuteSql(
                $"""
                DELETE FROM WorldEmergencyWarp WHERE PilotId IN (SELECT value->>'$.Id' FROM json_each({removed}));
                INSERT INTO WorldEmergencyWarp(
                    PilotId,ShipId,SystemId,StartedAt,Departing,OriginX,OriginY,OriginZ,
                    DestinationX,DestinationY,DestinationZ,WarpSpeed,ExitSpeed)
                SELECT value->>'$.PilotId',value->>'$.ShipId',value->>'$.SystemId',value->>'$.StartedAt',value->>'$.Departing',
                    value->>'$.OriginX',value->>'$.OriginY',value->>'$.OriginZ',value->>'$.DestinationX',value->>'$.DestinationY',
                    value->>'$.DestinationZ',value->>'$.WarpSpeed',value->>'$.ExitSpeed' FROM json_each({rows}) WHERE 1
                ON CONFLICT(PilotId) DO UPDATE SET ShipId=excluded.ShipId,SystemId=excluded.SystemId,StartedAt=excluded.StartedAt,
                    Departing=excluded.Departing,OriginX=excluded.OriginX,OriginY=excluded.OriginY,OriginZ=excluded.OriginZ,
                    DestinationX=excluded.DestinationX,DestinationY=excluded.DestinationY,DestinationZ=excluded.DestinationZ,
                    WarpSpeed=excluded.WarpSpeed,ExitSpeed=excluded.ExitSpeed
                """
            );
        }
    }
}
