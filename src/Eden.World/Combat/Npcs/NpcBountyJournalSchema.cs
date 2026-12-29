using System.Text.Json;
using Eden.Data.World.Combat;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Combat.Npcs;

internal static class NpcBountyJournalSchema
{
    internal const int Version = 246;
    internal const int TickIdentityVersion = 325;

    internal static void Configure(ModelBuilder model) =>
        model
            .Entity<NpcBounty>()
            .Property(row => row.Breakdown)
            .HasConversion(value => WriteBreakdown(value), json => json == null ? null : ReadBreakdown(json));

    internal static void Upgrade(WorldDbContext world)
    {
        if (!world.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('WorldNpcBounty')").Contains("Breakdown"))
        {
            world.Database.ExecuteSqlRaw("ALTER TABLE WorldNpcBounty ADD COLUMN Breakdown TEXT");
        }
    }

    internal static void UpgradeTickIdentity(WorldDbContext world)
    {
        // A system's first victim is journal context and can recur across ticks. Preserve old rows without guessing their deadlines.
        if (!world.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('WorldNpcBounty')").Contains("TickDueAt"))
        {
            world.Database.ExecuteSqlRaw("ALTER TABLE WorldNpcBounty ADD COLUMN TickDueAt INTEGER");
        }
        world.Database.ExecuteSqlRaw(
            """
            DROP INDEX IF EXISTS IX_WorldNpcBounty_NpcId;
            DROP INDEX IF EXISTS IX_WorldNpcBounty_NpcId_PilotId;
            CREATE INDEX IX_WorldNpcBounty_NpcId ON WorldNpcBounty(NpcId);
            CREATE UNIQUE INDEX IF NOT EXISTS IX_WorldNpcBounty_NpcId_PilotId_Time
                ON WorldNpcBounty(NpcId,PilotId,Time) WHERE TickDueAt IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS IX_WorldNpcBounty_PilotId_TickDueAt_SystemId
                ON WorldNpcBounty(PilotId,TickDueAt,SystemId) WHERE TickDueAt IS NOT NULL;
            """
        );
    }

    internal static bool ValidBreakdown(SavedNpcBountyBreakdown? breakdown) =>
        breakdown is null || breakdown.Counts is { Count: > 0 } counts && counts.All(pair => pair.Key > 0 && pair.Value > 0);

    internal static SavedNpcBountyBreakdown ReadBreakdown(string json) =>
        JsonSerializer.Deserialize<SavedNpcBountyBreakdown>(json) is { } breakdown && ValidBreakdown(breakdown)
            ? breakdown
            : throw new InvalidDataException("Invalid saved NPC bounty breakdown.");

    private static string? WriteBreakdown(SavedNpcBountyBreakdown? breakdown) =>
        breakdown is null ? null : JsonSerializer.Serialize(breakdown);
}
