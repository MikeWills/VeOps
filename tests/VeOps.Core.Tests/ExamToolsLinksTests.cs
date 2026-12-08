using VeOps.Core.Entities;
using VeOps.Core.ExamTools;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The link from a session here back to its page in ExamTools. The address shape (<c>/ve/sessions/{id}/</c>)
/// is the one ExamTools' own management page uses, taken from a live session on 2026-12-08.
/// </summary>
public class ExamToolsLinksTests
{
    [Theory]
    [InlineData("https://exam.tools", "6950a55a887662328eb6a169", "https://exam.tools/ve/sessions/6950a55a887662328eb6a169/")]
    [InlineData("https://exam.tools/", "6950a55a887662328eb6a169", "https://exam.tools/ve/sessions/6950a55a887662328eb6a169/")]
    [InlineData("https://examtools.dev", "abc", "https://examtools.dev/ve/sessions/abc/")]
    public void SessionUrl_IsTheManagementPageOnTheTeamsHost(string baseUrl, string sessionId, string expected)
    {
        Assert.Equal(expected, ExamToolsLinks.SessionUrl(baseUrl, sessionId));
    }

    [Fact]
    public void SessionUrl_EscapesTheId()
    {
        Assert.Equal("https://exam.tools/ve/sessions/a%2Fb%3Fc/", ExamToolsLinks.SessionUrl("https://exam.tools", "a/b?c"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://exam.tools")]
    public void SessionUrl_IsNullForAHostThatIsNotWebAddress_SoNothingUnsafeIsEverRendered(string baseUrl)
    {
        Assert.Null(ExamToolsLinks.SessionUrl(baseUrl, "abc"));
    }

    [Fact]
    public void ForSession_UsesTheTeamsOwnHost_WhenItHasOne()
    {
        var team = new Team { Name = "T", ExamToolsBaseUrl = "https://examtools.dev" };

        Assert.Equal("https://examtools.dev/ve/sessions/abc/", ExamToolsLinks.ForSession(team, "https://exam.tools", "abc"));
    }

    [Fact]
    public void ForSession_FallsBackToTheDeploymentDefault()
    {
        var team = new Team { Name = "T" };

        Assert.Equal("https://exam.tools/ve/sessions/abc/", ExamToolsLinks.ForSession(team, "https://exam.tools", "abc"));
    }
}
