using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The session roster does not show FCC application status (Mike, 2026-12-14: he reads that on
/// Applicant Status, and the roster's Payment column is the readiness signal). The three-light meter
/// was also unreadable: "Unmatched" is just a registered candidate with no FCC application yet.
/// </summary>
public class SessionRosterNoFccMeterTests
{
    private static string Detail() => File.ReadAllText(Path.Combine(
        RepositoryRoot(), "src", "VeOps.Web", "Pages", "SessionManager", "Detail.cshtml"));

    [Fact]
    public void ActiveRoster_HasNoMeterOrApplicationStatusColumn()
    {
        var markup = Detail();
        var start = markup.IndexOf("session-candidates", StringComparison.Ordinal);
        Assert.True(start > 0, "roster table not found");
        var roster = markup.Substring(start, markup.IndexOf("</table>", start, StringComparison.Ordinal) - start);

        Assert.DoesNotContain("class=\"meter\"", roster);
        Assert.DoesNotContain("MeterSegments", roster);
        Assert.DoesNotContain("<th>Application status</th>", roster);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, ".git")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
