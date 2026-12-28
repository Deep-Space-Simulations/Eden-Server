using System.Collections.Immutable;
using System.Text.Json;
using Eden.Data.World.Combat;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Runtime.Economy;

internal sealed partial class ResidentEconomy
{
    private sealed record StandingTickRow(long PilotId, long DueAt, ImmutableList<SavedKillPenalty> Penalties);

    private readonly SortedSet<(long DueAt, long PilotId)> _standingDeadlines = [];

    internal (long DueAt, long PilotId)[] DueStandings(long now)
    {
        using var owner = _owner.EnterShared("standing tick deadlines");
        EnsureLoaded();
        return _standingDeadlines.Count == 0 || _standingDeadlines.Min.DueAt > now
            ? []
            : _standingDeadlines.TakeWhile(tick => tick.DueAt <= now).ToArray();
    }

    private void StandingTickChanged(StandingTickRow? before, StandingTickRow? after)
    {
        if (before is null && after is not null)
        {
            _standingDeadlines.Add((after.DueAt, after.PilotId));
        }
        else if (before is not null && after is null)
        {
            _standingDeadlines.Remove((before.DueAt, before.PilotId));
        }
    }

    private void RegisterStandingTicks()
    {
        Register(
            new EconomyTable<SavedStandingTick, StandingTickRow>(
                "WorldStandingTick",
                row => new(row.PilotId, row.DueAt),
                row => new(row.PilotId, row.DueAt, row.Penalties),
                state => new SavedStandingTick
                {
                    PilotId = state.PilotId,
                    DueAt = state.DueAt,
                    Penalties = state.Penalties,
                },
                ProjectStandingTicks,
                "PilotId,DueAt,Penalties",
                reader => new(reader.GetInt64(1), reader.GetInt64(2), WorldDbContext.ReadPenalties(reader.GetString(3))),
                state => new(state.PilotId, state.DueAt),
                indexes: [new("PilotId", row => row.PilotId)],
                changed: StandingTickChanged,
                primaryColumn: null
            )
        );
    }

    private static void ProjectStandingTicks(WorldDbContext world, IReadOnlyList<EconomyChange<StandingTickRow>> changes)
    {
        foreach (var batch in changes.Chunk(ProjectionBatchSize))
        {
            var removed = batch.Where(change => change.Value is null).Select(change => change.Key).ToArray();
            if (removed.Length != 0)
            {
                world.Database.ExecuteSql(
                    $"""
                    DELETE FROM WorldStandingTick
                    WHERE (PilotId,DueAt) IN (SELECT value->>'$.Id',value->>'$.Part' FROM json_each({JsonSerializer.Serialize(removed)}))
                    """
                );
            }
            var rows = batch.Where(change => change.Value is not null).Select(change => change.Value).ToArray();
            if (rows.Length != 0)
            {
                world.Database.ExecuteSql(
                    $"""
                    INSERT INTO WorldStandingTick(PilotId,DueAt,Penalties)
                    SELECT value->>'$.PilotId',value->>'$.DueAt',value->'$.Penalties'
                    FROM json_each({JsonSerializer.Serialize(rows)}) WHERE 1
                    ON CONFLICT(PilotId,DueAt) DO UPDATE SET Penalties=excluded.Penalties
                    """
                );
            }
        }
    }
}
