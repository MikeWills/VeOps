using VeOps.Web;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// Turning a table into a CSV or a Discord post (#588). Discord does not render Markdown tables, so
/// the "Markdown" file is aligned text inside code fences, in blocks small enough to paste one at a
/// time under Discord's 2,000-character message cap.
/// </summary>
public class TableExportTests
{
    private static ExportTable Sample(params string[][] rows) =>
        new("Pending FCC grant", ["Candidate", "FRN", "Days pending"], [.. rows]);

    [Fact]
    public void Csv_HasAHeaderRow_AndOneRowPerLine_QuotedAndInTheSameColumnOrder()
    {
        var csv = TableExport.ToCsv(Sample(["Pat Example", "0012345678", "4"], ["Sam, Jr.", "0099999999", "—"]));

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("\"Candidate\",\"FRN\",\"Days pending\"", lines[0]);
        Assert.Equal("\"Pat Example\",\"0012345678\",\"4\"", lines[1]);
        Assert.Equal("\"Sam, Jr.\",\"0099999999\",\"—\"", lines[2]);
    }

    [Fact]
    public void Csv_NeutralisesSpreadsheetFormulas_InNames()
    {
        var csv = TableExport.ToCsv(Sample(["=HYPERLINK(\"http://evil\")", "1", "1"]));

        Assert.Contains("\"'=HYPERLINK(", csv);
    }

    [Fact]
    public void Csv_ForAnEmptyTable_IsJustTheHeader()
    {
        var lines = TableExport.ToCsv(Sample()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Single(lines);
    }

    [Fact]
    public void Discord_PutsTheTableInACodeFence_WithColumnsPaddedToAlign()
    {
        var md = TableExport.ToDiscordMarkdown(Sample(["Pat Example", "0012345678", "4"], ["Al", "1", "12"]), "Dec 7, 2026");

        Assert.StartsWith("**Pending FCC grant** — Dec 7, 2026", md);
        Assert.Contains("```", md);
        var rows = md.Split('\n').Where(l => l.StartsWith("Pat Example") || l.StartsWith("Al ")).ToList();
        Assert.Equal(2, rows.Count);
        // Aligned: both rows put the second column at the same offset.
        Assert.Equal(rows[0].IndexOf("0012345678", StringComparison.Ordinal), rows[1].IndexOf("1 ", StringComparison.Ordinal));
    }

    [Fact]
    public void Discord_SplitsALongTable_IntoBlocksUnderTheMessageLimit_RepeatingTheHeader()
    {
        var rows = Enumerable.Range(0, 200).Select(i => new[] { $"Candidate Number {i:D3}", "0012345678", "4" }).ToArray();

        var md = TableExport.ToDiscordMarkdown(Sample(rows), "Dec 7, 2026");

        var blocks = md.Split("```").Where((_, i) => i % 2 == 1).ToList();
        Assert.True(blocks.Count > 1);
        // The fence characters count against the cap, so a block plus its fences must still fit.
        Assert.All(blocks, b => Assert.True(b.Length + 8 <= 2000, $"block was {b.Length} characters"));
        Assert.All(blocks, b => Assert.Contains("Candidate", b.Split('\n').First(l => l.Length > 0)));
        // Nothing lost in the split.
        Assert.Equal(200, md.Split('\n').Count(l => l.StartsWith("Candidate Number")));
    }

    [Fact]
    public void Discord_CannotBeBrokenOutOfItsFence_ByABacktickInAName()
    {
        var md = TableExport.ToDiscordMarkdown(Sample(["Evil ``` @everyone", "1", "1"]), "Dec 7, 2026");

        // Exactly one opening and one closing fence, however the name is spelled.
        Assert.Equal(2, md.Split("```").Length - 1);
    }

    [Fact]
    public void Discord_ForAnEmptyTable_SaysSoInsteadOfPostingAnEmptyGrid()
    {
        var md = TableExport.ToDiscordMarkdown(Sample(), "Dec 7, 2026");

        Assert.Contains("Nobody", md, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("```", md);
    }

    [Fact]
    public void FileNames_AreSafeAndDated()
    {
        Assert.Equal("pending-fcc-grant-2026-12-07.csv", TableExport.FileName("Pending FCC grant", new DateOnly(2026, 12, 7), "csv"));
        Assert.Equal("recently-issued-2026-12-07.md", TableExport.FileName("Recently issued!", new DateOnly(2026, 12, 7), "md"));
    }
}
