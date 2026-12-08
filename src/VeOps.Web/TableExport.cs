using System.Text;
using System.Text.RegularExpressions;

namespace VeOps.Web;

/// <summary>A titled table of already-formatted text cells — what an export is built from (#588).</summary>
public record ExportTable(string Title, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>
/// Turns an <see cref="ExportTable"/> into a CSV or a Discord post. The page builds the table from the
/// same row values it renders, so an export has exactly the columns on screen and cannot drift from them.
///
/// <para><b>Discord does not render Markdown tables</b> — a pasted pipe table shows as raw text — so the
/// "Markdown" output is column-aligned text inside code fences. Discord also caps a message at 2,000
/// characters, so a long table is cut into blocks that each fit and each repeat the header; paste one
/// block per message.</para>
/// </summary>
public static class TableExport
{
    // 2,000 less the fences (```\n ... \n```) and a little headroom.
    private const int MaxBlockCharacters = 1900;

    /// <summary>CSV with a header row. Quoting and the spreadsheet-formula rule come from <see cref="CsvExport"/>.</summary>
    public static string ToCsv(ExportTable table)
    {
        var csv = new StringBuilder();
        csv.Append(CsvExport.Row([.. table.Headers])).Append("\r\n");
        foreach (var row in table.Rows)
        {
            csv.Append(CsvExport.Row([.. row])).Append("\r\n");
        }

        return csv.ToString();
    }

    public static string ToDiscordMarkdown(ExportTable table, string asOf)
    {
        var title = $"**{table.Title}** — {asOf}";
        if (table.Rows.Count == 0)
        {
            return $"{title}\n\nNobody on this list right now.\n";
        }

        var widths = table.Headers.Select((h, i) =>
            Math.Max(Clean(h).Length, table.Rows.Max(r => Clean(r[i]).Length))).ToArray();

        string Line(IReadOnlyList<string> cells) =>
            string.Join("  ", cells.Select((c, i) => Clean(c).PadRight(widths[i]))).TrimEnd();

        var header = Line(table.Headers);
        var rule = string.Join("  ", widths.Select(w => new string('-', w)));

        var output = new StringBuilder(title).Append("\n\n");
        var block = new StringBuilder();

        void StartBlock() => block.Clear().Append(header).Append('\n').Append(rule);
        void EndBlock() => output.Append("```\n").Append(block).Append("\n```\n\n");

        StartBlock();
        foreach (var row in table.Rows)
        {
            var line = Line(row);
            if (block.Length + 1 + line.Length > MaxBlockCharacters)
            {
                EndBlock();
                StartBlock();
            }

            block.Append('\n').Append(line);
        }

        EndBlock();
        return output.ToString().TrimEnd() + "\n";
    }

    /// <summary>"pending-fcc-grant-2026-12-07.csv" — lowercase, hyphenated, nothing a file system dislikes.</summary>
    public static string FileName(string title, DateOnly date, string extension) =>
        $"{Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')}-{date:yyyy-MM-dd}.{extension}";

    /// <summary>
    /// A cell inside a code fence. Backticks are replaced so a name can never close the fence early and
    /// let the rest render as live Discord markup (including an @everyone), and line breaks would split a row.
    /// </summary>
    private static string Clean(string? value) =>
        (value ?? string.Empty).Replace('`', '\'').Replace('\r', ' ').Replace('\n', ' ');
}
