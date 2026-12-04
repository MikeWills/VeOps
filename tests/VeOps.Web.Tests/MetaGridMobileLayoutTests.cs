using System.Text.RegularExpressions;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// On a phone every <c>.meta-grid</c> is one column with the label over the value; desktop puts the
/// label beside it. The two-up grid this replaced left ~60px per value beside a 118px label, so an
/// email or fee wrapped every few characters (Candidate and Session detail, 2026-12-03). CSS cannot
/// be rendered in xUnit, so this pins the *rules* — the rendered result was verified in the
/// harness described in docs/responsive-ui.md ("The stacked meta-grid").
/// </summary>
public class MetaGridMobileLayoutTests
{
    private static string Css() => File.ReadAllText(
        Path.Combine(RepositoryRoot(), "src", "VeOps.Web", "wwwroot", "css", "app.css"));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    // The desktop layer is the (min-width: ...) block that already sets .meta-grid columns.
    private static (string Base, string Desktop) Split(string css)
    {
        var desktopStart = css.IndexOf("repeat(auto-fit, minmax(300px, 1fr))", StringComparison.Ordinal);
        Assert.True(desktopStart > 0, "desktop .meta-grid rule not found");
        var mediaStart = css.LastIndexOf("@media", desktopStart, StringComparison.Ordinal);
        return (css[..mediaStart], css[mediaStart..]);
    }

    [Fact]
    public void BaseLayer_StacksLabelOverValue_InOneColumn()
    {
        var (baseLayer, _) = Split(Css());

        Assert.Matches(new Regex(@"\.meta-grid\s*\{\s*grid-template-columns:\s*minmax\(0,\s*1fr\);"), baseLayer);
        Assert.Matches(new Regex(@"\.meta-grid \.meta-item\s*\{[^}]*flex-direction:\s*column;"), baseLayer);
    }

    [Fact]
    public void DesktopLayer_RestoresLabelBesideValue()
    {
        var (_, desktop) = Split(Css());

        Assert.Matches(new Regex(@"\.meta-grid \.meta-item\s*\{[^}]*flex-direction:\s*row;"), desktop);
        Assert.Matches(new Regex(@"\.meta-grid \.meta-item \.k\s*\{[^}]*flex:\s*0 0 118px;"), desktop);
    }
}
