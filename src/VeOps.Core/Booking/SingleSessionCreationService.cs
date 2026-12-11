using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

public enum SingleSessionOutcome
{
    Created,
    ExamToolsNotConfigured,
    InvalidLength,

    /// <summary>The maximum participants was negative or absurdly large (0 is "no limit").</summary>
    InvalidMaxParticipants,

    /// <summary>The event name was longer than ExamTools' one-line title should be.</summary>
    InvalidEventName,

    /// <summary>The local time falls in a clock change's skipped hour, so it names no real moment.</summary>
    InvalidTime,
    InThePast,

    /// <summary>ExamTools already has a session starting at that minute.</summary>
    AlreadyThere,

    /// <summary>The team has no online session to copy; create one in ExamTools once.</summary>
    NothingToCopy,

    /// <summary>The team has never run a session for the chosen VEC, so there is nothing of that VEC's to copy.</summary>
    NoSessionForVec,
    Failed
}

/// <summary>
/// Makes one ExamTools session by hand — the Sessions page's "Create sessions" screen. The same
/// copy-the-newest-session path an approved booking and a recurring rule use
/// (<see cref="ExamToolsSessionTemplate"/>), so a hand-made session cannot differ from them in which
/// fields it sends. <b>This writes to the shared ExamTools</b> and ExamTools has no undo this app can
/// offer, so it refuses a start already in ExamTools (a double-click or a second person asking for
/// the same time) rather than make a duplicate, and only ever creates future, online sessions.
/// </summary>
public class SingleSessionCreationService(
    AppDbContext dbContext,
    IExamToolsClient examToolsClient,
    IOptions<ExamToolsOptions> examToolsOptions,
    TimeProvider timeProvider,
    ILogger<SingleSessionCreationService> logger)
{
    public async Task<SingleSessionOutcome> CreateAsync(
        Team team, DateOnly date, TimeOnly time, int durationMinutes, int userId, CancellationToken cancellationToken,
        string? vecCode = null, string? sessionIdentifier = null, int? maxParticipants = null, string? eventName = null) =>
        (await CreateWithStartAsync(team, date, time, durationMinutes, userId, cancellationToken, vecCode, sessionIdentifier, maxParticipants, eventName)).Outcome;

    /// <summary>
    /// <see cref="CreateAsync"/>, also reporting the start (UTC) it asked ExamTools for — null when nothing was made —
    /// so the caller can pull the session in at once and open it, instead of waiting for the next poll.
    /// </summary>
    public async Task<(SingleSessionOutcome Outcome, DateTime? StartUtc)> CreateWithStartAsync(
        Team team, DateOnly date, TimeOnly time, int durationMinutes, int userId, CancellationToken cancellationToken,
        string? vecCode = null, string? sessionIdentifier = null, int? maxParticipants = null, string? eventName = null)
    {
        if (!team.IsExamToolsConfigured)
        {
            return (SingleSessionOutcome.ExamToolsNotConfigured, null);
        }

        if (durationMinutes is < SessionSeriesService.MinDurationMinutes or > SessionSeriesService.MaxDurationMinutes)
        {
            return (SingleSessionOutcome.InvalidLength, null);
        }

        if (!SessionSeriesService.IsValidMaxParticipants(maxParticipants))
        {
            return (SingleSessionOutcome.InvalidMaxParticipants, null);
        }

        if (!SessionSeriesService.IsValidEventName(eventName))
        {
            return (SingleSessionOutcome.InvalidEventName, null);
        }

        var zoneId = await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == team.Id).Select(s => s.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken) ?? "America/New_York";

        DateTime startUtc;
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            var local = DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local))
            {
                return (SingleSessionOutcome.InvalidTime, null);
            }

            startUtc = ExamToolsSessionTemplate.Minute(TimeZoneInfo.ConvertTimeToUtc(local, zone));
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning(ex, "Creating a session for team {TeamId} failed: time zone {Zone} is unknown", team.Id, zoneId);
            return (SingleSessionOutcome.Failed, null);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (startUtc <= now)
        {
            return (SingleSessionOutcome.InThePast, null);
        }

        var credentials = ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl);
        try
        {
            var listed = await examToolsClient.GetTeamSessionsAsync(credentials, cancellationToken);
            if (listed.Any(s => ExamToolsSessionTemplate.Minute(s.Date) == startUtc))
            {
                return (SingleSessionOutcome.AlreadyThere, null);
            }

            // A VEC chosen on the form wins over the team's default; neither means "like the newest".
            var vec = string.IsNullOrWhiteSpace(vecCode) ? team.DefaultSessionVecCode : vecCode;
            var template = await ExamToolsSessionTemplate.LoadAsync(
                examToolsClient, credentials, listed, requireOnline: true, vec, cancellationToken);
            if (template is null)
            {
                return (string.IsNullOrWhiteSpace(vec) ? SingleSessionOutcome.NothingToCopy : SingleSessionOutcome.NoSessionForVec, null);
            }

            var body = ExamToolsSessionTemplate.BuildBody(
                template, team, startUtc, durationMinutes * 60, sessionIdentifier: sessionIdentifier, maxParticipants: maxParticipants, eventName: eventName);
            await examToolsClient.CreateSessionAsync(credentials, body, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Creating a session by hand failed for team {TeamId}", team.Id);
            return (SingleSessionOutcome.Failed, null);
        }

        dbContext.AddAuditLog(userId, "SessionCreatedByHand", nameof(Team), team.Id,
            $"Created an ExamTools session starting {startUtc:u}, {durationMinutes} minutes.", now, teamId: team.Id);
        await dbContext.SaveChangesAsync(cancellationToken);
        return (SingleSessionOutcome.Created, startUtc);
    }
}
