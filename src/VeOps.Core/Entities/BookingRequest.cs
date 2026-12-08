namespace VeOps.Core.Entities;

/// <summary>
/// A candidate's request for an exam time (#580). It becomes a session only when a lead or Session
/// Manager approves one of its <see cref="Slots"/>.
///
/// <para><b>Up to three alternative times, one exam.</b> A candidate may offer several times for the
/// same sitting. Approving one closes the rest <i>silently</i> (<see cref="BookingSlotStatus.Superseded"/>)
/// — a candidate who has just been approved must never also be told "declined" for the others. The
/// only decline email is for the whole request, and only when nothing was approved. See
/// <c>docs/booking.md</c>.</para>
///
/// <para><b>This table holds PII</b> (name, email, call sign) for people who may never become a
/// <see cref="Candidate"/>. It is deleted on the same schedule as candidate PII, never kept longer.</para>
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

    public BookingStatus Status { get; set; } = BookingStatus.Pending;

    public DateTime CreatedUtc { get; set; }

    // One marker per email, each both the "needs sending" filter and the idempotency guard, saved
    // right after its own send — the same shape as Candidate.RegistrationConfirmationSentUtc. Null
    // stays null on a failed send, so the next tick retries.

    /// <summary>"We got your request", to the candidate. Never set for a request already decided when the scan reached it — that candidate gets the decision, not a receipt after the fact.</summary>
    public DateTime? ReceiptSentUtc { get; set; }

    /// <summary>The notice to the lead(s) covering the offered times and their Session Manager(s).</summary>
    public DateTime? StaffNoticeSentUtc { get; set; }

    /// <summary>The approved or declined email to the candidate. Never set for Expired: nothing is sent for an expiry.</summary>
    public DateTime? DecisionEmailSentUtc { get; set; }

    /// <summary>The times offered. Each one's start and end are frozen when the request is made, so a team editing its durations later never moves a booking.</summary>
    public List<BookingRequestSlot> Slots { get; } = [];

    /// <summary>Who approved or declined it. Null while pending, and after an expiry, which nobody decides. Restrict: a decision records what a person did, so deleting that person is refused, like every other history reference.</summary>
    public int? DecidedByUserId { get; set; }
    public User? DecidedByUser { get; set; }
    public DateTime? DecidedUtc { get; set; }
}

/// <summary>One time a candidate offered. The overlap check at approval reads these, never the request.</summary>
public class BookingRequestSlot
{
    public int Id { get; set; }

    public int BookingRequestId { get; set; }
    public BookingRequest BookingRequest { get; set; } = null!;

    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }

    public BookingSlotStatus Status { get; set; } = BookingSlotStatus.Open;

    /// <summary>
    /// When the ExamTools session for this approved time was created (or found already made). Both the
    /// "needs a session" filter and the idempotency guard, like every other marker here; null stays
    /// null on a failed create so the next run retries.
    /// </summary>
    public DateTime? ExamToolsSessionCreatedUtc { get; set; }

    /// <summary>
    /// The lead who runs this time, recorded at approval from the windows covering it. It is who the
    /// created session names as its team lead (their Session Manager's call sign — see
    /// <c>ExamToolsLeadCallsign</c>). Null on a slot approved before this was recorded, which resolves
    /// it from the windows when the session is created.
    /// </summary>
    public int? LeadUserId { get; set; }
    public User? LeadUser { get; set; }

    /// <summary>Frozen with the time when the request is made: the saved location the candidate saw beside it, or null for online.</summary>
    public int? TeamLocationId { get; set; }
    public TeamLocation? TeamLocation { get; set; }

    /// <summary>
    /// True when the ExamTools session was already there and was adopted rather than made by this app.
    /// Cancelling the booking never deletes an adopted session: it cannot be told apart from one a
    /// person made, and "never touch a session this app did not create" is the rule.
    /// </summary>
    public bool ExamToolsSessionAdopted { get; set; }

    /// <summary>
    /// Why the session has not been created, or why one was left in place when the booking was
    /// cancelled — plain words for staff, shown beside the booking. Cleared when the session is made.
    /// </summary>
    public string? SessionNote { get; set; }

    /// <summary>
    /// A cancelled booking's session has been dealt with: deleted in ExamTools, or deliberately left
    /// (see <see cref="SessionNote"/>). Both the "needs removing" filter and the idempotency guard,
    /// like every other marker here; null stays null on a failed delete so the next run retries.
    /// </summary>
    public DateTime? ExamToolsSessionClosedOutUtc { get; set; }
}

/// <summary>
/// Stored state of one offered time. A slot that becomes unusable on its own (another candidate is
/// approved into it, its window is removed, its start passes) is <b>not</b> a stored state: that is
/// worked out when the approval screen is drawn, so nothing has to keep it in step.
/// </summary>
public enum BookingSlotStatus
{
    Open = 0,
    Approved = 1,

    /// <summary>Closed because another slot of the same request was approved, or the request ended. Never an email.</summary>
    Superseded = 2,

    /// <summary>The approved time was cancelled by staff. Frees the time again; its session, if one was made, is removed.</summary>
    Cancelled = 3
}

public enum BookingStatus
{
    Pending = 0,
    Approved = 1,
    Declined = 2,

    /// <summary>Still pending when its last open slot passed; set by a scan-based job, never by a person.</summary>
    Expired = 3,

    /// <summary>An approved request that staff cancelled afterwards.</summary>
    Cancelled = 4
}
