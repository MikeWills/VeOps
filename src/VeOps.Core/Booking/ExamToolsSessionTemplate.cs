using System.Globalization;
using System.Text.Json.Nodes;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

/// <summary>
/// The one way this app builds a new ExamTools session: a copy of the team's most recent session with
/// a different start and length and the team's standard texts. Shared by the booking path (#580
/// Phase 2) and the recurring-session path (Phase 3) so the two cannot drift on which fields they send.
/// </summary>
internal static class ExamToolsSessionTemplate
{
    /// <summary>
    /// The fields ExamTools' own form posts. Anything else on a stored definition is server
    /// bookkeeping (<c>created</c>, <c>owner</c>, <c>ownerDoc</c>, <c>teamDoc</c>, <c>instanceDoc</c>,
    /// <c>__v</c>…) that must not go back in a create. A whitelist rather than a blacklist: a field
    /// ExamTools adds later is left out until someone has looked at it.
    /// </summary>
    private static readonly string[] FormFields =
    [
        "team", "teamLoc", "vec", "teamLeadCallsign", "summary", "duration", "online_session", "schedule_only",
        "prereg_required", "invite_only", "no_pin", "max_participants", "elements", "test_fee", "time_zone",
        "start_date", "city", "state", "zip", "emailRegistrationName", "externalRegistrationLink", "formattedAddr",
        "address", "location", "geoPoint", "cveNotification", "contactEmail", "interval", "description",
        "notes", "emailText"
    ];

    /// <summary>The newest session's full definition, or null when the team has no session or its definition cannot be read.</summary>
    public static async Task<JsonObject?> LoadAsync(
        IExamToolsClient client, ExamToolsCredentials credentials, IReadOnlyList<ExamToolsSession> listed,
        CancellationToken cancellationToken)
    {
        var newest = listed
            .Where(s => !string.IsNullOrEmpty(s.SessionDef?.Id))
            .OrderByDescending(s => s.Date)
            .FirstOrDefault();
        return newest is null
            ? null
            : await client.GetSessionDefinitionAsync(credentials, newest.SessionDef!.Id!, cancellationToken);
    }

    public static JsonObject BuildBody(JsonObject template, Entities.Team team, DateTime startUtc, int durationSeconds)
    {
        var body = new JsonObject();
        foreach (var field in FormFields)
        {
            if (template.TryGetPropertyValue(field, out var value))
            {
                body[field] = value?.DeepClone();
            }
        }

        body["_id"] = null; // null is what makes the call a create
        body["start_date"] = startUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        body["duration"] = durationSeconds;

        // The team's standard text wins; with none set, the copied session's text is kept rather than blanked.
        if (!string.IsNullOrEmpty(team.SessionPublicNotes))
        {
            body["notes"] = team.SessionPublicNotes;
        }

        if (!string.IsNullOrEmpty(team.SessionApplicantNotes))
        {
            body["emailText"] = team.SessionApplicantNotes;
        }

        return body;
    }

    /// <summary>Start times are compared to the minute, in UTC: ExamTools' feed carries seconds this app never sets.</summary>
    public static DateTime Minute(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
        return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
    }
}
