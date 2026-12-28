using System.Collections.Immutable;

namespace Eden.Data.World.Combat;

public sealed record SavedKillPenalty(int SourceId, int SystemId, int CorporationId, int TypeId, double Fraction);

public sealed class SavedStandingTick
{
    public long PilotId { get; init; }
    public long DueAt { get; init; }
    public ImmutableList<SavedKillPenalty> Penalties { get; set; } = [];
}
