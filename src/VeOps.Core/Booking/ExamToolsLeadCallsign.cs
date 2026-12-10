using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <summary>
/// The call sign ExamTools wants as <c>teamLeadCallsign</c> when a session is created (#580,
/// Phase 2). Decided 2026-12-07: it is the <b>Session Manager the lead operates under</b>, not the
/// lead's own call sign — a Session Manager or admin uses their own, a TeamLead uses their manager's.
///
/// <para>Null when there is none to give. <c>User.CallSign</c> is optional (a Session Manager need
/// not be licensed for the app to work), so a window can resolve to nothing; the availability page
/// warns about that up front and creating a session must refuse rather than send a blank. A TeamLead's
/// <c>ManagedByUser</c> must be loaded, and each holder's <c>VolunteerExaminer</c> too.</para>
/// </summary>
public static class ExamToolsLeadCallsign
{
    public static string? Resolve(User lead)
    {
        var holder = lead.Role == UserRole.TeamLead ? lead.ManagedByUser : lead;
        // The linked VE record first: it is the person's one real record, so a call sign typed on the
        // login too would be a second copy to keep in step. The login's own is the fallback for an
        // account with no VE link (2026-12-10).
        var callSign = (holder?.VolunteerExaminer?.CallSign ?? holder?.CallSign)?.Trim();
        return string.IsNullOrEmpty(callSign) ? null : callSign;
    }
}
