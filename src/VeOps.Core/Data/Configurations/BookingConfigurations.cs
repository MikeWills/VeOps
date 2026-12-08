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
        // Restrict: a location in use is refused at the service with a plain message, never quietly turned into "online".
        b.HasOne(w => w.TeamLocation).WithMany().HasForeignKey(w => w.TeamLocationId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class TeamLocationConfiguration : IEntityTypeConfiguration<TeamLocation>
{
    public void Configure(EntityTypeBuilder<TeamLocation> b)
    {
        b.HasIndex(l => new { l.TeamId, l.ExamToolsLocationId }).IsUnique();
        b.HasOne(l => l.Team).WithMany().HasForeignKey(l => l.TeamId).OnDelete(DeleteBehavior.Cascade);
        b.Property(l => l.ExamToolsLocationId).HasMaxLength(64).IsRequired();
        b.Property(l => l.Name).HasMaxLength(200).IsRequired();
    }
}

public class BookingRequestConfiguration : IEntityTypeConfiguration<BookingRequest>
{
    public void Configure(EntityTypeBuilder<BookingRequest> b)
    {
        b.HasIndex(r => new { r.TeamId, r.Status });
        b.HasOne(r => r.Team).WithMany().HasForeignKey(r => r.TeamId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(r => r.DecidedByUser).WithMany().HasForeignKey(r => r.DecidedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.Property(r => r.CandidateName).HasMaxLength(200).IsRequired();
        b.Property(r => r.CallSign).HasMaxLength(16);
        b.Property(r => r.Email).HasMaxLength(254).IsRequired();
    }
}

public class BookingRequestSlotConfiguration : IEntityTypeConfiguration<BookingRequestSlot>
{
    public void Configure(EntityTypeBuilder<BookingRequestSlot> b)
    {
        b.HasOne(s => s.BookingRequest).WithMany(r => r.Slots).HasForeignKey(s => s.BookingRequestId).OnDelete(DeleteBehavior.Cascade);

        // Deliberately NOT unique on start: lengths vary, so two bookings can overlap without sharing
        // a start. Overlap is checked in a transaction at approval. The index is for that range query.
        b.HasIndex(s => new { s.StartUtc, s.EndUtc });

        // The one rule the schema can state outright: a request is approved into exactly one time.
        // A filtered unique index, so any number of Superseded/Open slots remain legal.
        b.HasIndex(s => s.BookingRequestId).IsUnique().HasFilter($"\"Status\" = {(int)BookingSlotStatus.Approved}");

        // SetNull: the lead's account going away must not take a booking with it (their windows cascade; the booking is the candidate's).
        b.HasOne(s => s.LeadUser).WithMany().HasForeignKey(s => s.LeadUserId).OnDelete(DeleteBehavior.SetNull);
        b.HasOne(s => s.TeamLocation).WithMany().HasForeignKey(s => s.TeamLocationId).OnDelete(DeleteBehavior.Restrict);
        b.Property(s => s.ExamToolsSessionAdopted).HasDefaultValue(false);
        b.Property(s => s.SessionNote).HasMaxLength(500);
    }
}
