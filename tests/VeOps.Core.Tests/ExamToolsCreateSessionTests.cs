using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.ExamTools;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The ExamTools client's first writes (#580, Phase 2): reading a session's definition and creating a
/// session. Shapes are from the examtools.dev capture of 2026-11-19 and the read of a live definition
/// on 2026-12-08 (<c>docs/examtools-api.md</c>, "Creating a session").
/// </summary>
public class ExamToolsCreateSessionTests
{
    private const string LoginPage = "<!DOCTYPE html><html><body>Sign in to ExamTools</body></html>";

    private sealed record Seen(HttpMethod Method, string Path, string? Body);

    private sealed class Handler(params HttpResponseMessage[] replies) : HttpMessageHandler
    {
        public int Logins { get; private set; }
        public List<Seen> Requests { get; } = [];
        private int _next;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/ve/login")
            {
                Logins++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Seen(request.Method, request.RequestUri!.AbsolutePath, body));
            var reply = _next < replies.Length ? replies[_next] : replies[^1];
            _next++;
            return reply;
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Html() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(LoginPage, Encoding.UTF8, "text/html")
    };

    private static ExamToolsCredentials Credentials() =>
        new(TeamId: 1, BaseUrl: "https://examtools.dev", Username: "ve@example.org", Password: "pw", TeamCode: "MARC");

    private static ExamToolsClient Create(Handler handler) => new(NullLogger<ExamToolsClient>.Instance, handler);

    private static JsonObject Body() => new() { ["_id"] = null, ["summary"] = "Testing", ["duration"] = 3600 };

    [Fact]
    public async Task CreateSession_PostsTheDefinitionAsJson_ToTheAddEditEndpoint()
    {
        var handler = new Handler(Json(HttpStatusCode.OK, "{}"));

        await Create(handler).CreateSessionAsync(Credentials(), Body(), CancellationToken.None);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/api/veUser/addEditSession", sent.Path);
        var posted = JsonNode.Parse(sent.Body!)!.AsObject();
        Assert.True(posted.ContainsKey("_id"));
        Assert.Null(posted["_id"]);
        Assert.Equal("Testing", posted["summary"]!.GetValue<string>());
        Assert.Equal(3600, posted["duration"]!.GetValue<int>());
    }

    [Fact]
    public async Task CreateSession_AForbiddenWithExamToolsOwnMessage_IsARefusalNotAnExpiredCookie()
    {
        // The real shape of "Invalid Team". Re-logging in would just collect the same answer.
        var handler = new Handler(Json(HttpStatusCode.Forbidden,
            """{"type":"ForbiddenError","message":"Invalid Team","data":"","code":403}"""));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => Create(handler).CreateSessionAsync(Credentials(), Body(), CancellationToken.None));

        Assert.Contains("Invalid Team", ex.Message);
        Assert.Equal(1, handler.Logins);          // the first login only; no second one
        Assert.Single(handler.Requests);          // posted once, not retried
    }

    [Fact]
    public async Task CreateSession_ASignInPage_TakesOneReloginAndOneRetry()
    {
        var handler = new Handler(Html(), Json(HttpStatusCode.OK, "{}"));

        await Create(handler).CreateSessionAsync(Credentials(), Body(), CancellationToken.None);

        Assert.Equal(2, handler.Logins);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CreateSession_ASignInPageTwice_Fails_InsteadOfLooping()
    {
        var handler = new Handler(Html(), Html());

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Create(handler).CreateSessionAsync(Credentials(), Body(), CancellationToken.None));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CreateSession_AnyOtherStatus_Throws()
    {
        var handler = new Handler(Json(HttpStatusCode.InternalServerError, "{}"));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Create(handler).CreateSessionAsync(Credentials(), Body(), CancellationToken.None));
    }

    [Fact]
    public async Task GetSessionDefinition_ReadsTheEditFormsDefinition_IncludingTheTwoTexts()
    {
        var handler = new Handler(Json(HttpStatusCode.OK, """{"_id":"def1","notes":"# Public","emailText":"## Next steps"}"""));

        var definition = await Create(handler).GetSessionDefinitionAsync(Credentials(), "def1", CancellationToken.None);

        Assert.Equal("/api/veUser/addEditSession/def1", Assert.Single(handler.Requests).Path);
        Assert.Equal("# Public", definition!["notes"]!.GetValue<string>());
        Assert.Equal("## Next steps", definition["emailText"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetSessionDefinition_NotFound_IsNull()
    {
        var handler = new Handler(Json(HttpStatusCode.NotFound, "{}"));

        Assert.Null(await Create(handler).GetSessionDefinitionAsync(Credentials(), "gone", CancellationToken.None));
    }
}
