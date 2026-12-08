using System.Globalization;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

public enum RecurringRuleResult
{
    Success,
    NotFound,

    /// <summary>A value was outside its allowed range.</summary>
    Invalid,

    /// <summary>The team is already at <see cref="RecurringSessionRuleService.MaxRulesPerTeam"/> rules.</summary>
    TooMany
}

/// <summary>One rule as the settings screen reads and writes it; <see cref="Id"/> is null for a new one.</summary>
public record RecurringRuleInput(
    int? Id, RecurrenceOrdinal Ordinal, DayOfWeek Weekday, int StartMinuteOfDay, int DurationMinutes, int DaysAhead, bool Enabled)
{
    public const int MinDurationMinutes = 5;
    public const int MaxDurationMinutes = 480;
    public const int MinDaysAhead = 7;
    public const int MaxDaysAhead = 180;

    public bool IsValid() =>
        Enum.IsDefined(Ordinal)
        && Enum.IsDefined(Weekday)
        && StartMinuteOfDay is >= 0 and < 1440
        && DurationMinutes is >= MinDurationMinutes and <= MaxDurationMinutes
        && DaysAhead is >= MinDaysAhead and <= MaxDaysAhead;
}

/// <summary>
/// A team's recurring-session rules (#580, Phase 3): add, change, remove. Removing or changing a rule
/// never touches a session it already created — see <see cref="RecurringSessionRule"/>.
/// </summary>
public class RecurringSessionRuleService(AppDbContext dbContext, TimeProvider timeProvider)
{
    /// <summary>More than this is a mistake, not a schedule, and each one is a standing instruction to write to ExamTools.</summary>
    public const int MaxRulesPerTeam = 10;

    public async Task<IReadOnlyList<RecurringSessionRule>> ListAsync(int teamId, CancellationToken cancellationToken) =>
        await dbContext.RecurringSessionRules.AsNoTracking()
            .Where(r => r.TeamId == teamId)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

    public async Task<RecurringRuleResult> SaveAsync(int teamId, RecurringRuleInput input, int userId, CancellationToken cancellationToken)
    {
        if (!await dbContext.Teams.AnyAsync(t => t.Id == teamId, cancellationToken))
        {
            return RecurringRuleResult.NotFound;
        }

        if (!input.IsValid())
        {
            return RecurringRuleResult.Invalid;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        RecurringSessionRule rule;
        if (input.Id is { } id)
        {
            // Scoped by team, so another team's rule id is simply not found.
            var existing = await dbContext.RecurringSessionRules.SingleOrDefaultAsync(r => r.Id == id && r.TeamId == teamId, cancellationToken);
            if (existing is null)
            {
                return RecurringRuleResult.NotFound;
            }

            rule = existing;
        }
        else
        {
            if (await dbContext.RecurringSessionRules.CountAsync(r => r.TeamId == teamId, cancellationToken) >= MaxRulesPerTeam)
            {
                return RecurringRuleResult.TooMany;
            }

            rule = new RecurringSessionRule { TeamId = teamId, CreatedUtc = now };
            dbContext.RecurringSessionRules.Add(rule);
        }

        rule.Ordinal = input.Ordinal;
        rule.Weekday = input.Weekday;
        rule.StartMinuteOfDay = input.StartMinuteOfDay;
        rule.DurationMinutes = input.DurationMinutes;
        rule.DaysAhead = input.DaysAhead;
        rule.Enabled = input.Enabled;

        dbContext.AddAuditLog(userId, "TeamRecurringRuleSaved", nameof(Team), teamId,
            $"Recurring sessions: {Describe(input.Ordinal, input.Weekday, input.StartMinuteOfDay)}, {input.DurationMinutes} min, " +
            $"{input.DaysAhead} days ahead, {(input.Enabled ? "on" : "off")}{(input.Id is null ? " (new rule)" : "")}.",
            now, teamId: teamId);

        await dbContext.SaveChangesAsync(cancellationToken);
        return RecurringRuleResult.Success;
    }

    public async Task<RecurringRuleResult> DeleteAsync(int teamId, int ruleId, int userId, CancellationToken cancellationToken)
    {
        var rule = await dbContext.RecurringSessionRules
            .Include(r => r.Occurrences)
            .SingleOrDefaultAsync(r => r.Id == ruleId && r.TeamId == teamId, cancellationToken);
        if (rule is null)
        {
            return RecurringRuleResult.NotFound;
        }

        dbContext.RecurringSessionRules.Remove(rule); // its recorded dates go with it
        dbContext.AddAuditLog(userId, "TeamRecurringRuleDeleted", nameof(Team), teamId,
            $"Recurring sessions: removed {Describe(rule.Ordinal, rule.Weekday, rule.StartMinuteOfDay)}. Sessions it already made were left alone.",
            timeProvider.GetUtcNow().UtcDateTime, teamId: teamId);

        await dbContext.SaveChangesAsync(cancellationToken);
        return RecurringRuleResult.Success;
    }

    /// <summary>"3rd Tuesday at 6:30 PM", the way a person would say the rule.</summary>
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
