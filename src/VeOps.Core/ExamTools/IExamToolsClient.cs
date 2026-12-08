using System.Text.Json.Nodes;

namespace VeOps.Core.ExamTools;

/// <summary>
/// Read-only client for the ExamTools/HamStudy VE API. Wrapped in an interface so ingestion
/// logic can be unit tested without live calls (per the spec's testing rules).
/// </summary>
public interface IExamToolsClient
{
    /// <summary>
    /// Every "pend" (not-yet-closed) session for the team — despite the name, this endpoint never
    /// returns a closed ("done") session, no matter how far in the past; see
    /// <see cref="GetTeamClosedSessionsAsync"/> for those. Confirmed live 2026-07-28 against real
    /// HRCC data — see docs/examtools-api.md.
    /// </summary>
    Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken);

    /// <summary>
    /// Closed ("done") sessions for the team on or between the two dates — <b>both ends
    /// inclusive</b>. A completely separate feed from <see cref="GetTeamSessionsAsync"/>, which
    /// never surfaces closed sessions at all. See docs/examtools-api.md's "Closed sessions are a
    /// separate feed" section for how this was discovered.
    ///
    /// <para><b>ExamTools' own bound is exclusive</b> and the implementation compensates by asking
    /// for one day more. This used to be documented as half-open and left to the caller, which cost
    /// months of silent data loss: the historical import chunks by calendar month and passed an
    /// inclusive month-end, so <i>every chunk dropped its final day</i> — found 2026-08-10 when a VE
    /// who had worked on 31 May appeared to have been inactive since the previous August. An API
    /// whose contract is the opposite of what every caller means is the wrong place to be clever, so
    /// the adjustment lives here, once, rather than at each call site.</para>
    /// </summary>
    Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken);

    /// <summary>Registered applicants for one session, including PII — handle results per the PII logging rules.</summary>
    Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken);

    /// <summary>Full VE roster for one session (callsign + display name for every VE credited) — see ExamToolsFullExport.</summary>
    Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken);

    /// <summary>One applicant's full detail, including graded exam results — see ExamToolsApplicantDetail. Handle results per the PII logging rules, same as GetSessionApplicantsAsync.</summary>
    Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken);

    /// <summary>
    /// One session's <b>VEC archive</b> — the zip a Session Manager uploads to their VEC (issue #197).
    /// The only endpoint on this interface that returns bytes; <paramref name="vecCode"/> is
    /// <c>Vec.MatchCode</c>, lower-cased by the implementation.
    ///
    /// <para>Contains the session's signed paperwork, so the bytes are <b>candidate PII</b> — never
    /// log them, and see docs/pii-purge.md before storing them anywhere.</para>
    ///
    /// <para>A session ExamTools has not marked complete answers
    /// <see cref="VecArchiveDownloadOutcome.SessionNotComplete"/> rather than throwing: it is the
    /// expected, self-correcting case, and the operator can fix it themselves.</para>
    /// </summary>
    Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken);

    // The two members below are this client's first writes (#580, Phase 2). They have default bodies
    // that refuse, so a test fake written for the read-only surface keeps compiling and a call to a
    // write it never set up fails loudly instead of quietly doing nothing.

    /// <summary>
    /// A session's full definition as ExamTools' own edit form reads it
    /// (<c>GET /api/veUser/addEditSession/{definitionId}</c>), including the two standard text boxes
    /// (<c>notes</c>, <c>emailText</c>) that the plain session detail does not carry. Null on a 404.
    /// <paramref name="sessionDefinitionId"/> is <c>sessionDef._id</c>, not the per-date session id.
    /// </summary>
    Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not read session definitions.");

    /// <summary>
    /// Creates a session: <c>POST /api/veUser/addEditSession</c> with <c>_id: null</c>. Throws unless
    /// ExamTools answers 200 — a refusal is an exception the caller must treat as "not created".
    /// ExamTools returns no id for what it made, so a caller that needs to know whether a create
    /// landed looks the start time up in the team's session list.
    /// </summary>
    Task CreateSessionAsync(ExamToolsCredentials credentials, JsonObject definition, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not create sessions.");

    /// <summary>
    /// Deletes a session: <c>DELETE /api/veUser/addEditSession/{definitionId}</c>, no body (captured and
    /// verified on two examtools.dev sandbox sessions). <paramref name="sessionDefinitionId"/> is
    /// <c>sessionDef._id</c>. A session that is already gone counts as done, so a retry after a delete
    /// that landed but was not recorded finishes quietly; any other refusal throws.
    /// </summary>
    Task DeleteSessionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not delete sessions.");

    /// <summary>
    /// The team's saved locations, online and physical. Read-only: the team's object id comes from
    /// <c>GET /api/teams/team</c> (matched on the team code), then
    /// <c>GET /api/teams/{teamObjectId}/locations</c>. Throws when this login does not belong to that team.
    /// </summary>
    Task<IReadOnlyList<ExamToolsLocation>> GetTeamLocationsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This client does not read locations.");
}
