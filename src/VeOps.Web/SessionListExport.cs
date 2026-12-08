using System.Globalization;
using VeOps.Core.Uls;

namespace VeOps.Web;

/// <summary>One session for the Sessions CSV (#590). Session facts only — there is deliberately no candidate field.</summary>
public record SessionExportRow(
    DateTime StartUtc, int DurationMinutes, string Team, string Vec, string? ExtId, string StatusLabel, string? ZoomJoinUrl);

/// <summary>Builds the Sessions export, dated the way a person would write it down: Eastern time, not UTC.</summary>
public static class SessionListExport
{
    public static ExportTable ToTable(IEnumerable<SessionExportRow> sessions)
    {
        string[] headers = ["Date", "Day", "Start (ET)", "End (ET)", "Duration (min)", "Team", "VEC", "Session ID", "Status", "Zoom link"];

        var rows = sessions.Select(s =>
        {
            var start = UlsSchedule.ToEastern(s.StartUtc);
            var end = start.AddMinutes(s.DurationMinutes);
            return (IReadOnlyList<string>)new[]
            {
                start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                start.ToString("dddd", CultureInfo.InvariantCulture),
                start.ToString("h:mm tt", CultureInfo.InvariantCulture),
                end.ToString("h:mm tt", CultureInfo.InvariantCulture),
                s.DurationMinutes.ToString(CultureInfo.InvariantCulture),
                s.Team, s.Vec, s.ExtId ?? "", s.StatusLabel, s.ZoomJoinUrl ?? ""
            };
        }).ToList();

        return new ExportTable("Sessions", headers, rows);
    }
}
