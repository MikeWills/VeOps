using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.ExamTools;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Two more ExamTools calls (#580 follow-ups): deleting a session and reading a team's saved
/// locations. The delete is the shape captured on examtools.dev (<c>DELETE
/// /api/veUser/addEditSession/{definitionId}</c>, no body, verified on two sandbox sessions); the
/// location fields were read from live data on 2026-12-08 (<c>_id</c>, <c>type</c>, <c>addrName</c>,
/// <c>addr</c>, <c>city</c>, <c>state</c>, <c>zip</c>, <c>location</c> as a GeoJSON point).
/// </summary>
public class ExamToolsLocationAndDeleteTests
{
    private const string LoginPage = "<!DOCTYPE html><html><body>Sign in to ExamTools</body></html>";

    private sealed record Seen(HttpMethod Method, string Path, string? Body);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Logins { get; private set; }
        public List<Seen> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/ve/login")
            {
                Logins++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Seen(request.Method, request.RequestUri!.AbsolutePath, body));
            return reply(request);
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

    // ---- delete ----

    [Fact]
    public async Task DeleteSession_SendsADeleteWithNoBody_ToTheDefinitionsUrl()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, "{}"));

        await Create(handler).DeleteSessionAsync(Credentials(), "def-123", CancellationToken.None);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Delete, sent.Method);
        Assert.Equal("/api/veUser/addEditSession/def-123", sent.Path);
        Assert.True(string.IsNullOrEmpty(sent.Body));
    }

    [Fact]
    public async Task DeleteSession_ASessionAlreadyGone_IsDone_NotAnError()
    {
        // A retry after a delete that landed but was not recorded must finish quietly.
        var handler = new Handler(_ => Json(HttpStatusCode.NotFound, """{"message":"Not found"}"""));

        await Create(handler).DeleteSessionAsync(Credentials(), "def-123", CancellationToken.None);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DeleteSession_ASignInPage_TakesOneReloginAndOneRetry()
    {
        var calls = 0;
        var handler = new Handler(_ => ++calls == 1 ? Html() : Json(HttpStatusCode.OK, "{}"));

        await Create(handler).DeleteSessionAsync(Credentials(), "def-123", CancellationToken.None);

        Assert.Equal(2, handler.Logins);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task DeleteSession_ARefusal_ThrowsWithExamToolsMessage_AndIsNotRetried()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.Forbidden,
            """{"type":"ForbiddenError","message":"Not your session","data":"","code":403}"""));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => Create(handler).DeleteSessionAsync(Credentials(), "def-123", CancellationToken.None));

        Assert.Contains("Not your session", ex.Message);
        Assert.Single(handler.Requests);
    }

    // ---- locations ----

    private const string Teams = """
        [
          {"team":"obj-other","teamDoc":{"teamId":"OTHER"}},
          {"team":"obj-marc","teamDoc":{"teamId":"MARC"}}
        ]
        """;

    private const string Locations = """
        [
          {"_id":"loc-online","type":"bare","team":"obj-marc","addrName":"Online","city":"Mankato","state":"MN","zip":"56001-"},
          {"_id":"loc-hall","type":"full","team":"obj-marc","addrName":"Fire hall","addr":"100 East Main Street",
           "city":"Mankato","state":"MN","zip":"56001","location":{"type":"Point","coordinates":[-93.99,44.16]},"gmapsAddrString":"x"}
        ]
        """;

    [Fact]
    public async Task GetTeamLocations_FindsTheTeamsObjectIdByItsCode_ThenReadsItsLocations()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/teams/team" => Json(HttpStatusCode.OK, Teams),
            "/api/teams/obj-marc/locations" => Json(HttpStatusCode.OK, Locations),
            _ => Json(HttpStatusCode.NotFound, "{}")
        });

        var locations = await Create(handler).GetTeamLocationsAsync(Credentials(), CancellationToken.None);

        Assert.Equal(["/api/teams/team", "/api/teams/obj-marc/locations"], handler.Requests.Select(r => r.Path));
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Equal(2, locations.Count);

        var hall = Assert.Single(locations, l => l.Type == "full");
        Assert.Equal("loc-hall", hall.Id);
        Assert.Equal("Fire hall", hall.AddrName);
        Assert.Equal("100 East Main Street", hall.Addr);
        Assert.Equal("Mankato", hall.City);
        Assert.Equal("MN", hall.State);
        Assert.Equal("56001", hall.Zip);
        Assert.NotNull(hall.Location);
        Assert.Equal("Point", hall.Location!["type"]!.GetValue<string>());

        var online = Assert.Single(locations, l => l.Type == "bare");
        Assert.Null(online.Addr);
        Assert.Null(online.Location);
    }

    [Fact]
    public async Task GetTeamLocations_TheTeamCodeMatchIgnoresCase()
    {
        var handler = new Handler(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/teams/team" => Json(HttpStatusCode.OK, Teams),
            _ => Json(HttpStatusCode.OK, "[]")
        });
        var creds = Credentials() with { TeamCode = "marc" };

        await Create(handler).GetTeamLocationsAsync(creds, CancellationToken.None);

        Assert.Equal("/api/teams/obj-marc/locations", handler.Requests[1].Path);
    }

    [Fact]
    public async Task GetTeamLocations_ALoginThatIsNotOnThatTeam_ThrowsInsteadOfGuessing()
    {
        var handler = new Handler(_ => Json(HttpStatusCode.OK, """[{"team":"obj-other","teamDoc":{"teamId":"OTHER"}}]"""));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Create(handler).GetTeamLocationsAsync(Credentials(), CancellationToken.None));

        Assert.Single(handler.Requests);
    }
}
