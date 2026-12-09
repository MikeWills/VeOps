using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

public record RecurringSessionResult(int Created, int Adopted, int Failed);

/// <summary>
/// Creates the ExamTools sessions a team's standing rules name (#580, Phase 3) — "the 3rd Tuesday at
/// 6:30 PM" — through the same copy-the-newest-session path an approved booking uses
/// (<see cref="ExamToolsSessionTemplate"/>).
///
/// <para><b>Scan-based and retry-safe, like every job here.</b> Each pass works out the dates every
/// enabled rule names between now and its look-ahead, drops the ones a <see cref="RecurringSessionOccurrence"/>
/// already records, and deals with the rest. The occurrence row is saved straight after each create. A
/// crash between "ExamTools accepted it" and "recorded" is healed the way Phase 2's is: ExamTools
/// returns no id, so the team's session list is read first and a session already at that start (to
/// the minute) is adopted instead of created again.</para>
///
/// <para><b>One session per start, however many rules name it.</b> A start already in ExamTools — made
/// by hand, by an approved booking, or earlier in this very pass for another rule — is adopted. That
/// differs from bookings on purpose: two candidates can want one time with two leads, but a rule is a
/// schedule, and two schedules landing on one start is a duplicated schedule.</para>
///
/// <para><b>A rule is a recipe, not an owner.</b> Changing or disabling one never touches a session
/// already created, and a date recorded as done is never made again — so deleting a generated session
/// in ExamTools sticks. A failure never escapes: nothing is recorded for it and the next pass retries.</para>
/// </summary>
public class RecurringSessionCreationService(
    AppDbContext dbContext,
    IExamToolsClient examToolsClient,
    IOptions<ExamToolsOptions> examToolsOptions,
    TimeProvider timeProvider,
    ILogger<RecurringSessionCreationService> logger)
{
    private sealed record Due(RecurringSessionRule Rule, DateTime StartUtc);

    public async Task<RecurringSessionResult> RunAsync(Team team, CancellationToken cancellationToken)
    {
        if (!team.IsExamToolsConfigured)
        {
            logger.LogInformation("Recurring-session creation skipped for team {TeamId}: ExamTools is not configured", team.Id);
            return new RecurringSessionResult(0, 0, 0);
        }

        var rules = await dbContext.RecurringSessionRules
            .Where(r => r.TeamId == team.Id && r.Enabled)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);
        if (rules.Count == 0)
        {
            return new RecurringSessionResult(0, 0, 0);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var zoneId = await dbContext.TeamBookingSettings
            .Where(s => s.TeamId == team.Id).Select(s => s.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken) ?? "America/New_York";
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning(ex, "Recurring-session creation for team {TeamId} skipped: time zone {Zone} is unknown", team.Id, zoneId);
            return new RecurringSessionResult(0, 0, rules.Count);
        }

        var ruleIds = rules.Select(r => r.Id).ToList();
        var recorded = (await dbContext.RecurringSessionOccurrences
                .Where(o => ruleIds.Contains(o.RuleId))
                .Select(o => new { o.RuleId, o.StartUtc })
                .ToListAsync(cancellationToken))
            .Select(o => (o.RuleId, Start: ExamToolsSessionTemplate.Minute(o.StartUtc)))
            .ToHashSet();

        var due = rules
            .SelectMany(rule => RecurrenceCalculator
                .StartsBetween(rule.Ordinal, rule.Weekday, rule.StartMinuteOfDay, zone, now, now.AddDays(rule.DaysAhead))
                .Select(start => new Due(rule, ExamToolsSessionTemplate.Minute(start))))
            .Where(d => !recorded.Contains((d.Rule.Id, d.StartUtc)))
            .OrderBy(d => d.StartUtc).ThenBy(d => d.Rule.Id)
            .ToList();
        if (due.Count == 0)
        {
            return new RecurringSessionResult(0, 0, 0);
        }

        var credentials = ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl);

        IReadOnlyList<ExamToolsSession> listed;
        try
        {
            listed = await examToolsClient.GetTeamSessionsAsync(credentials, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Recurring-session creation for team {TeamId} could not read the team's sessions; will retry", team.Id);
            return new RecurringSessionResult(0, 0, due.Count);
        }

        var startsInExamTools = listed.Select(s => ExamToolsSessionTemplate.Minute(s.Date)).ToHashSet();

        JsonObject? template = null;
        var created = 0;
        var adopted = 0;

        foreach (var item in due)
        {
            if (startsInExamTools.Contains(item.StartUtc))
            {
                await RecordAsync(team, item, now, adopted: true, cancellationToken);
                adopted++;
                continue;
            }

            try
            {
                template ??= await ExamToolsSessionTemplate.LoadAsync(
                    examToolsClient, credentials, listed, requireOnline: false, team.DefaultSessionVecCode, cancellationToken);
                if (template is null)
                {
                    logger.LogWarning(
                        "Recurring-session creation for team {TeamId} has no session to copy; create a session in ExamTools once and the next pass will use it",
                        team.Id);
                    return new RecurringSessionResult(created, adopted, due.Count - created - adopted);
                }

                var body = ExamToolsSessionTemplate.BuildBody(template, team, item.StartUtc, item.Rule.DurationMinutes * 60);
                await examToolsClient.CreateSessionAsync(credentials, body, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Stop here: the next date would meet the same refusal, and nothing is recorded for
                // this one, so the next pass tries it again.
                logger.LogWarning(ex, "Recurring-session creation failed for team {TeamId}, rule {RuleId}; will retry", team.Id, item.Rule.Id);
                return new RecurringSessionResult(created, adopted, due.Count - created - adopted);
            }

            startsInExamTools.Add(item.StartUtc);
            await RecordAsync(team, item, now, adopted: false, cancellationToken);
            created++;
        }

        return new RecurringSessionResult(created, adopted, 0);
    }

    private async Task RecordAsync(Team team, Due item, DateTime now, bool adopted, CancellationToken cancellationToken)
    {
        dbContext.RecurringSessionOccurrences.Add(new RecurringSessionOccurrence
        {
            RuleId = item.Rule.Id,
            StartUtc = item.StartUtc,
            CreatedUtc = now,
            Adopted = adopted
        });
        dbContext.AddAuditLog(null, "RecurringSessionCreated", nameof(RecurringSessionRule), item.Rule.Id,
            $"ExamTools session for the recurring rule, starting {item.StartUtc:u}: {(adopted ? "found already in ExamTools" : "created")}.",
            now, teamId: team.Id);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
