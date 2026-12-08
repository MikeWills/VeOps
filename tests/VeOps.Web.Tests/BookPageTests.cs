using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>The anonymous candidate booking page (#580, PR 3): reachable with no sign-in, 404 for a team that does not exist.</summary>
public class BookPageTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public BookPageTests(WebAppFactory factory) => _factory = factory;

    private HttpClient Anonymous() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task ThePage_RendersForAnAnonymousVisitor_AndIsCaseInsensitiveOnTheTeamCode()
    {
        using var client = Anonymous();

        var response = await client.GetAsync("/Book/test");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Book an exam time", body);
        Assert.Contains("TEST-TEAM", body);
    }

    [Fact]
    public async Task AnUnknownTeamCode_Is404_NotAnEmptyPage()
    {
        using var client = Anonymous();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Book/NOPE")).StatusCode);
    }

    [Fact]
    public async Task ChoosingALevelWithNoWindows_SaysNothingIsOpen_WithoutError()
    {
        using var client = Anonymous();

        var response = await client.GetAsync("/Book/TEST?level=Technician");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no times open", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task APostWithoutTheAntiforgeryToken_IsRefused()
    {
        using var client = Anonymous();

        var response = await client.PostAsync("/Book/TEST", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["name"] = "Pat", ["email"] = "pat@example.org" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
