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
        "notes", "emailText", "extId"
    ];

    /// <summary>The newest session's full definition, or null when the team has no session or its definition cannot be read.</summary>
    public static Task<JsonObject?> LoadAsync(
        IExamToolsClient client, ExamToolsCredentials credentials, IReadOnlyList<ExamToolsSession> listed,
        CancellationToken cancellationToken) =>
        LoadAsync(client, credentials, listed, requireOnline: false, vecCode: null, cancellationToken);

    public static Task<JsonObject?> LoadAsync(
        IExamToolsClient client, ExamToolsCredentials credentials, IReadOnlyList<ExamToolsSession> listed,
        bool requireOnline, CancellationToken cancellationToken) =>
        LoadAsync(client, credentials, listed, requireOnline, vecCode: null, cancellationToken);

    /// <summary>How many recent definitions are read while looking for an online one before giving up.</summary>
    private const int MaxDefinitionsToTry = 8;

    /// <summary>
    /// The newest session's definition, or — when <paramref name="requireOnline"/> — the newest
    /// <i>online</i> one, or — when <paramref name="vecCode"/> is given — the newest one run for that
    /// VEC. An online booking must not be created as an in-person session just because the team's
    /// latest session happened to be one, and a session for one VEC must not carry another's fee,
    /// seats or texts; guessing the fields from nothing is worse than saying so. So this reads back
    /// through recent sessions (newest first, one request each, at most <see cref="MaxDefinitionsToTry"/>)
    /// and returns null when none qualifies.
    /// </summary>
    public static async Task<JsonObject?> LoadAsync(
        IExamToolsClient client, ExamToolsCredentials credentials, IReadOnlyList<ExamToolsSession> listed,
        bool requireOnline, string? vecCode, CancellationToken cancellationToken)
    {
        vecCode = string.IsNullOrWhiteSpace(vecCode) ? null : vecCode.Trim();
        var definitionIds = listed
            .Where(s => !string.IsNullOrEmpty(s.SessionDef?.Id))
            .OrderByDescending(s => s.Date)
            .Select(s => s.SessionDef!.Id!)
            .Distinct()
            .Take(requireOnline || vecCode is not null ? MaxDefinitionsToTry : 1);

        foreach (var id in definitionIds)
        {
            var definition = await client.GetSessionDefinitionAsync(credentials, id, cancellationToken);
            if (definition is not null
                && (!requireOnline || IsOnline(definition))
                && (vecCode is null || IsVec(definition, vecCode)))
            {
                return definition;
            }
        }

        return null;
    }

    /// <summary>ExamTools' <c>vec</c> field, compared without regard to case.</summary>
    public static bool IsVec(JsonObject definition, string vecCode) =>
        definition.TryGetPropertyValue("vec", out var node) && node is JsonValue v
        && v.TryGetValue<string>(out var code) && string.Equals(code, vecCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>ExamTools' <c>online_session</c> flag; a definition that omits it is read as online, the form's default.</summary>
    public static bool IsOnline(JsonObject definition) =>
        !(definition.TryGetPropertyValue("online_session", out var flag) && flag is JsonValue v
          && v.TryGetValue<bool>(out var online) && !online);

    /// <param name="callSign">The lead's Session Manager's call sign, sent as <c>teamLeadCallsign</c>; null keeps the copied session's (recurring sessions have no lead).</param>
    /// <param name="location">A saved physical location for an in-person session (#575); null leaves the copied session's place alone.</param>
    /// <param name="sessionIdentifier">
    /// ExamTools' "Session Identifier" (<c>extId</c>) for this one session. Null means "not chosen": the team's
    /// default applies, or with none the copied session's is kept. Anything else, blank included, is sent as given.
    /// </param>
    /// <param name="maxParticipants">
    /// ExamTools' <c>max_participants</c> for this one session; 0 is "no limit". Null means "not chosen": the
    /// team's default applies, or with none the copied session's is kept.
    /// </param>
    /// <param name="eventName">
    /// ExamTools' event name (<c>summary</c>) for this session. Blank means "not chosen": the team's default
    /// applies, or with none the copied session's is kept.
    /// </param>
    public static JsonObject BuildBody(
        JsonObject template, Entities.Team team, DateTime startUtc, int durationSeconds,
        string? callSign = null, Entities.TeamLocation? location = null, string? sessionIdentifier = null,
        int? maxParticipants = null, string? eventName = null)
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

        if (sessionIdentifier is not null)
        {
            body["extId"] = sessionIdentifier.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(team.DefaultSessionIdentifier))
        {
            body["extId"] = team.DefaultSessionIdentifier.Trim();
        }

        if (!string.IsNullOrWhiteSpace(eventName))
        {
            body["summary"] = eventName.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(team.DefaultEventName))
        {
            body["summary"] = team.DefaultEventName.Trim();
        }

        if (maxParticipants is { } max)
        {
            body["max_participants"] = max;
        }
        else if (team.DefaultMaxParticipants is { } teamMax)
        {
            body["max_participants"] = teamMax;
        }

        if (callSign is not null)
        {
            body["teamLeadCallsign"] = callSign;
        }

        if (location is not null)
        {
            // Field mapping read from live data 2026-12-08 (see TeamLocation): addr -> address, location ->
            // geoPoint, city/state/zip unchanged. formattedAddr is empty on every real in-person session
            // that was read, so it is blanked rather than left carrying another place's.
            body["online_session"] = false;
            body["teamLoc"] = location.ExamToolsLocationId;
            body["address"] = location.Address ?? "";
            body["city"] = location.City ?? "";
            body["state"] = location.State ?? "";
            body["zip"] = location.Zip ?? "";
            body["geoPoint"] = string.IsNullOrWhiteSpace(location.GeoPointJson) ? null : JsonNode.Parse(location.GeoPointJson);
            body["formattedAddr"] = "";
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
