using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

public enum SeriesOutcome
{
    Ok,
    ExamToolsNotConfigured,

    /// <summary>A value was out of range, or the dates do not make a range.</summary>
    InvalidInput,

    /// <summary>The team has no online session to copy; create one in ExamTools once.</summary>
    NothingToCopy,

    /// <summary>The team has never run a session for the chosen VEC, so there is nothing of that VEC's to copy.</summary>
    NoSessionForVec,
    Failed
}

/// <param name="StartMinuteOfDay">Minutes after local midnight the session starts (18:30 is 1110).</param>
/// <param name="SessionIdentifier">ExamTools' Session Identifier for these sessions. Null means "not chosen" (see <see cref="ExamToolsSessionTemplate.BuildBody"/>).</param>
/// <param name="MaxParticipants">ExamTools' maximum participants; 0 is no limit, null keeps the copied session's.</param>
/// <param name="VecCode">The VEC whose newest session is copied; null or blank uses the team's default, and with none, the newest session.</param>
/// <param name="EventName">ExamTools' event name for every session; null or blank keeps the copied session's.</param>
public record SeriesInput(
    RecurrenceOrdinal Ordinal, DayOfWeek Weekday, int StartMinuteOfDay, int DurationMinutes,
    DateOnly From, DateOnly Through, string? SessionIdentifier, int? MaxParticipants = null,
    string? VecCode = null, string? EventName = null);

public record SeriesDate(DateTime StartUtc, DateTime LocalStart, bool AlreadyThere);

public record SeriesPreview(SeriesOutcome Outcome, IReadOnlyList<SeriesDate> Dates);

public record SeriesResult(SeriesOutcome Outcome, int Created, int AlreadyThere, int Remaining);

/// <summary>
/// Makes every session of a pattern between two dates — "the 3rd Tuesday at 6:30 PM, March 1 through
/// December 31" — <b>once, and stops</b>. Nothing is remembered afterwards and no job revisits it.
/// (It replaced a standing rule that a background job kept working on, which a team did not want:
/// they decide how far ahead to go, up to a year.)
///
/// <para><b>This writes to the shared ExamTools and it has no undo this app can offer</b>, so the screen
/// previews the dates first (<see cref="PreviewAsync"/>) and only <see cref="CreateAsync"/> writes. A date
/// that already has a session at that start, to the minute, is left alone, so running it twice, or over
/// sessions made by hand, makes no duplicates. Past dates are never made. It copies the team's newest
/// online session like every other create path (<see cref="ExamToolsSessionTemplate"/>).</para>
/// </summary>
public class SessionSeriesService(
    AppDbContext dbContext,
    IExamToolsClient examToolsClient,
    IOptions<ExamToolsOptions> examToolsOptions,
    TimeProvider timeProvider,
    ILogger<SessionSeriesService> logger)
{
    public const int MinDurationMinutes = 5;
    public const int MaxDurationMinutes = 480;

    /// <summary>More than this is a typo, not a cap; 0 is "no limit".</summary>
    public const int MaxParticipantsCeiling = 10_000;

    /// <summary>ExamTools' event name is a one-line title; more than this is a paste gone wrong.</summary>
    public const int MaxEventNameLength = 200;

    public static bool IsValidEventName(string? value) => value is null || value.Length <= MaxEventNameLength;

    public static bool IsValidMaxParticipants(int? value) => value is null or >= 0 and <= MaxParticipantsCeiling;

    /// <summary>A year, with a day for a leap year: nobody wants more than a year of sessions in ExamTools at once.</summary>
    public const int MaxSpanDays = 366;

    private static bool IsValid(SeriesInput input) =>
        Enum.IsDefined(input.Ordinal)
        && Enum.IsDefined(input.Weekday)
        && input.StartMinuteOfDay is >= 0 and < 1440
        && input.DurationMinutes is >= MinDurationMinutes and <= MaxDurationMinutes
        && IsValidMaxParticipants(input.MaxParticipants)
        && IsValidEventName(input.EventName)
        && input.Through >= input.From
        && input.Through.DayNumber - input.From.DayNumber < MaxSpanDays;

    /// <summary>The dates the series would make, each marked if ExamTools already has a session at that start. Writes nothing.</summary>
    public async Task<SeriesPreview> PreviewAsync(Team team, SeriesInput input, CancellationToken cancellationToken)
    {
        var (outcome, dates, _) = await PlanAsync(team, input, cancellationToken);
        return new SeriesPreview(outcome, dates);
    }

    public async Task<SeriesResult> CreateAsync(Team team, SeriesInput input, int userId, CancellationToken cancellationToken)
    {
        var (outcome, dates, listed) = await PlanAsync(team, input, cancellationToken);
        if (outcome != SeriesOutcome.Ok)
        {
            return new SeriesResult(outcome, 0, 0, 0);
        }

        var credentials = ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl);
        var todo = dates.Where(d => !d.AlreadyThere).ToList();
        var alreadyThere = dates.Count - todo.Count;
        if (todo.Count == 0)
        {
            return new SeriesResult(SeriesOutcome.Ok, 0, alreadyThere, 0);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var created = 0;
        try
        {
            // A VEC chosen on the form wins over the team's default; neither means "like the newest".
            var vec = string.IsNullOrWhiteSpace(input.VecCode) ? team.DefaultSessionVecCode : input.VecCode;
            var template = await ExamToolsSessionTemplate.LoadAsync(
                examToolsClient, credentials, listed!, requireOnline: true, vec, cancellationToken);
            if (template is null)
            {
                return new SeriesResult(
                    string.IsNullOrWhiteSpace(vec) ? SeriesOutcome.NothingToCopy : SeriesOutcome.NoSessionForVec,
                    0, alreadyThere, todo.Count);
            }

            foreach (var date in todo)
            {
                var body = ExamToolsSessionTemplate.BuildBody(
                    template, team, date.StartUtc, input.DurationMinutes * 60,
                    sessionIdentifier: input.SessionIdentifier, maxParticipants: input.MaxParticipants, eventName: input.EventName);
                await examToolsClient.CreateSessionAsync(credentials, body, cancellationToken);
                created++;
                dbContext.AddAuditLog(userId, "SessionCreatedBySeries", nameof(Team), team.Id,
                    $"Created an ExamTools session starting {date.StartUtc:u}, {input.DurationMinutes} minutes (a series).",
                    now, teamId: team.Id);
                await dbContext.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Stop at the first refusal: the next date would meet the same one. What was made stays made, and
            // running the series again skips it.
            logger.LogWarning(ex, "Creating a series of sessions failed for team {TeamId} after {Created} of {Total}", team.Id, created, todo.Count);
            return new SeriesResult(SeriesOutcome.Failed, created, alreadyThere, todo.Count - created);
        }

        return new SeriesResult(SeriesOutcome.Ok, created, alreadyThere, 0);
    }

    private async Task<(SeriesOutcome Outcome, IReadOnlyList<SeriesDate> Dates, IReadOnlyList<ExamToolsSession>? Listed)> PlanAsync(
        Team team, SeriesInput input, CancellationToken cancellationToken)
    {
        if (!team.IsExamToolsConfigured)
        {
            return (SeriesOutcome.ExamToolsNotConfigured, [], null);
        }

        if (!IsValid(input))
        {
            return (SeriesOutcome.InvalidInput, [], null);
        }

        var zoneId = await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == team.Id).Select(s => s.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken) ?? "America/New_York";
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning(ex, "Creating a series for team {TeamId} failed: time zone {Zone} is unknown", team.Id, zoneId);
            return (SeriesOutcome.Failed, [], null);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var fromUtc = LocalMidnightUtc(input.From, zone);
        var throughUtc = LocalMidnightUtc(input.Through.AddDays(1), zone);
        // StartsBetween is exclusive at the front: step back a second so a session at exactly midnight counts,
        // and never start before now so a past date is never made.
        var after = fromUtc.AddSeconds(-1) > now ? fromUtc.AddSeconds(-1) : now;
        var starts = RecurrenceCalculator.StartsBetween(
            input.Ordinal, input.Weekday, input.StartMinuteOfDay, zone, after, throughUtc.AddSeconds(-1));

        IReadOnlyList<ExamToolsSession> listed;
        try
        {
            listed = await examToolsClient.GetTeamSessionsAsync(
                ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Creating a series for team {TeamId} could not read the team's sessions", team.Id);
            return (SeriesOutcome.Failed, [], null);
        }

        var inExamTools = listed.Select(s => ExamToolsSessionTemplate.Minute(s.Date)).ToHashSet();
        var dates = starts
            .Select(utc => ExamToolsSessionTemplate.Minute(utc))
            .Distinct()
            .Select(utc => new SeriesDate(utc, TimeZoneInfo.ConvertTimeFromUtc(utc, zone), inExamTools.Contains(utc)))
            .ToList();
        return (SeriesOutcome.Ok, dates, listed);
    }

    private static DateTime LocalMidnightUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>"3rd Tuesday at 6:30 PM", the way a person would say the pattern.</summary>
    public static string Describe(RecurrenceOrdinal ordinal, DayOfWeek weekday, int startMinuteOfDay)
    {
        var which = ordinal switch
        {
            RecurrenceOrdinal.First => "1st",
            RecurrenceOrdinal.Second => "2nd",
            RecurrenceOrdinal.Third => "3rd",
            RecurrenceOrdinal.Fourth => "4th",
            _ => "last"
        };
        var time = new DateTime(2000, 1, 1).AddMinutes(startMinuteOfDay).ToString("h:mm tt", CultureInfo.InvariantCulture);
        return $"{which} {weekday} at {time}";
    }
}
