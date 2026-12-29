using System.Collections.Immutable;
using System.Text.Json;
using Eden.Data.World.Characters;
using Eden.Data.World.Combat;
using Eden.World.Characters;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Storage;

public sealed partial class WorldDbContext
{
    internal static ImmutableList<SavedKillPenalty> ReadPenalties(string json) =>
        JsonSerializer.Deserialize<ImmutableList<SavedKillPenalty>>(json) ?? throw new InvalidDataException("Missing NPC penalties.");

    private static void ConfigureInteractionHistory(ModelBuilder model)
    {
        model.Entity<SavedCombatReport>().ToTable("WorldCombatReport").HasKey(r => r.Id);
        model.Entity<SavedCombatReport>().HasOne<Pilot>().WithMany().HasForeignKey(r => r.PilotId);
        model.Entity<SavedCombatReport>().HasIndex(r => r.SourceKey).IsUnique();
        model
            .Entity<SavedCombatReport>()
            .HasIndex(r => new
            {
                r.PilotId,
                r.IsLoss,
                r.Id,
            });
        model.Entity<SavedCombatDamage>().ToTable("WorldCombatDamage").HasKey(d => new { d.VictimId, d.AttackerId });
        var tick = model.Entity<SavedStandingTick>();
        tick.ToTable("WorldStandingTick").HasKey(row => new { row.PilotId, row.DueAt });
        tick.HasOne<Pilot>().WithMany().HasForeignKey(row => row.PilotId).OnDelete(DeleteBehavior.Cascade);
        tick.Property(row => row.Penalties)
            .HasConversion(rows => JsonSerializer.Serialize(rows, JsonSerializerOptions.Default), json => ReadPenalties(json));
        model.Entity<SavedNpcStanding>().ToTable("WorldNpcStanding").HasKey(s => new { s.PilotId, s.SourceId });
        model.Entity<SavedNpcStanding>().HasOne<Pilot>().WithMany().HasForeignKey(s => s.PilotId);
        model.Entity<SavedStandingTransaction>().ToTable("WorldStandingTransaction").HasKey(t => t.Id);
        model.Entity<SavedStandingTransaction>().HasOne<Pilot>().WithMany().HasForeignKey(t => t.PilotId);
        model
            .Entity<SavedStandingTransaction>()
            .HasIndex(t => new
            {
                t.PilotId,
                t.SourceId,
                t.Id,
            });
    }
}
