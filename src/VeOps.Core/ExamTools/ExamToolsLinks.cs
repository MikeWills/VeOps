using VeOps.Core.Entities;

namespace VeOps.Core.ExamTools;

/// <summary>
/// Addresses of pages in ExamTools' own web app, for links from this one. The host is the team's
/// (<c>Team.ExamToolsBaseUrl</c>, else the deployment default), the same fallback the API client uses,
/// so a team practicing on examtools.dev links to examtools.dev and never to the real site.
/// </summary>
public static class ExamToolsLinks
{
    /// <summary>
    /// The page ExamTools manages a session from: <c>{host}/ve/sessions/{id}/</c>. Null unless the host
    /// is an http(s) address, so a mistyped or hostile host setting can never become a link
    /// (<c>javascript:</c> in an <c>href</c> would run when clicked).
    /// </summary>
    public static string? SessionUrl(string baseUrl, string examToolsSessionId)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var host)
            || (host.Scheme != Uri.UriSchemeHttps && host.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return $"{host.GetLeftPart(UriPartial.Authority)}/ve/sessions/{Uri.EscapeDataString(examToolsSessionId)}/";
    }

    public static string? ForSession(Team team, string globalDefaultBaseUrl, string examToolsSessionId) =>
        SessionUrl(
            string.IsNullOrWhiteSpace(team.ExamToolsBaseUrl) ? globalDefaultBaseUrl : team.ExamToolsBaseUrl,
            examToolsSessionId);
}
