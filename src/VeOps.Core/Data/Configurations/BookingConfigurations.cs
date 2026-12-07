using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VeOps.Core.Entities;

namespace VeOps.Core.Data.Configurations;

/// <summary>Model configuration for candidate booking (#580). All four tables are a team's own and cascade with it.</summary>
public class TeamBookingSettingsConfiguration : IEntityTypeConfiguration<TeamBookingSettings>
{
    public void Configure(EntityTypeBuilder<TeamBookingSettings> b)
    {
        // The team id is the key: one settings row per team, enforced by the schema.
        b.HasKey(s => s.TeamId);
        b.HasOne(s => s.Team).WithMany().HasForeignKey(s => s.TeamId).OnDelete(DeleteBehavior.Cascade);
        b.Property(s => s.TimeZoneId).HasMaxLength(64).IsRequired();
    }
}

public class TeamBookingDurationConfiguration : IEntityTypeConfiguration<TeamBookingDuration>
{
    public void Configure(EntityTypeBuilder<TeamBookingDuration> b)
    {
        b.HasIndex(d => new { d.TeamId, d.Level }).IsUnique();
        b.HasOne(d => d.Team).WithMany().HasForeignKey(d => d.TeamId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class AvailabilityWindowConfiguration : IEntityTypeConfiguration<AvailabilityWindow>
{
    public void Configure(EntityTypeBuilder<AvailabilityWindow> b)
    {
        // Not unique: several windows on one date are normal. The lookup is "this team, this date range".
        b.HasIndex(w => new { w.TeamId, w.Date });
        b.HasOne(w => w.Team).WithMany().HasForeignKey(w => w.TeamId).OnDelete(DeleteBehavior.Cascade);
        // Cascade, not Restrict like most keys to User: a window is the lead's own availability,
        // meaningless once the account is gone, and refusing to delete a lead over next month's
        // open hours would be a reason nobody could act on.
        b.HasOne(w => w.LeadUser).WithMany().HasForeignKey(w => w.LeadUserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class BookingRequestConfiguration : IEntityTypeConfiguration<BookingRequest>
{
    public void Configure(EntityTypeBuilder<BookingRequest> b)
    {
        // Deliberately NOT unique on (TeamId, StartUtc): booking lengths vary, so two bookings can
        // overlap without sharing a start. Overlap is checked in a transaction at approval.
        b.HasIndex(r => new { r.TeamId, r.Status, r.StartUtc });
        b.HasOne(r => r.Team).WithMany().HasForeignKey(r => r.TeamId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(r => r.DecidedByUser).WithMany().HasForeignKey(r => r.DecidedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.Property(r => r.CandidateName).HasMaxLength(200).IsRequired();
        b.Property(r => r.CallSign).HasMaxLength(16);
        b.Property(r => r.Email).HasMaxLength(254).IsRequired();
    }
}
