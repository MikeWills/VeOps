using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VeOps.Core.Entities;

namespace VeOps.Core.Data.Configurations;

/// <summary>Model configuration for recurring sessions (#580, Phase 3). Both tables are a team's own and cascade with it.</summary>
public class RecurringSessionRuleConfiguration : IEntityTypeConfiguration<RecurringSessionRule>
{
    public void Configure(EntityTypeBuilder<RecurringSessionRule> b)
    {
        b.HasIndex(r => r.TeamId);
        b.HasOne(r => r.Team).WithMany().HasForeignKey(r => r.TeamId).OnDelete(DeleteBehavior.Cascade);

        // Defaults in the model, not just the C# initializers: a raw INSERT (the legacy-secrets
        // tests write Teams that way) must not trip a NOT NULL column.
        b.Property(r => r.Enabled).HasDefaultValue(true);
        b.Property(r => r.DaysAhead).HasDefaultValue(60);
        b.Property(r => r.DurationMinutes).HasDefaultValue(90);
        b.Property(r => r.StartMinuteOfDay).HasDefaultValue(18 * 60 + 30);
    }
}

public class RecurringSessionOccurrenceConfiguration : IEntityTypeConfiguration<RecurringSessionOccurrence>
{
    public void Configure(EntityTypeBuilder<RecurringSessionOccurrence> b)
    {
        // The idempotency guard: a rule can deal with a given start exactly once, enforced by the schema.
        b.HasIndex(o => new { o.RuleId, o.StartUtc }).IsUnique();
        b.HasOne(o => o.Rule).WithMany(r => r.Occurrences).HasForeignKey(o => o.RuleId).OnDelete(DeleteBehavior.Cascade);
    }
}
