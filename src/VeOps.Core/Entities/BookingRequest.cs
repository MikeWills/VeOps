namespace VeOps.Core.Entities;

/// <summary>
/// A candidate's request for an exam time (#580). It becomes a session only when a lead or Session
/// Manager approves it.
///
/// <para><b>Start and end are frozen here</b> when the request is made, so a team editing its
/// durations later never moves an existing booking.</para>
///
/// <para><b>This table holds PII</b> (name, email, call sign) for people who may never become a
/// <see cref="Candidate"/>. Retention for it must be settled before the public booking page ships;
/// see <c>docs/booking.md</c>.</para>
/// </summary>
public class BookingRequest
{
    public int Id { get; set; }

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    public string CandidateName { get; set; } = string.Empty;
    public string? CallSign { get; set; }
    public string Email { get; set; } = string.Empty;

    public ExamLevels Levels { get; set; }

    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }

    public BookingStatus Status { get; set; } = BookingStatus.Pending;

    public DateTime CreatedUtc { get; set; }

    /// <summary>Who approved or declined it. Null while pending, and after an expiry, which nobody decides. Restrict: a decision records what a person did, so deleting that person is refused, like every other history reference.</summary>
    public int? DecidedByUserId { get; set; }
    public User? DecidedByUser { get; set; }
    public DateTime? DecidedUtc { get; set; }
}

public enum BookingStatus
{
    Pending = 0,
    Approved = 1,
    Declined = 2,

    /// <summary>Still pending when its start time passed; set by a scan-based job, never by a person.</summary>
    Expired = 3
}
