using Xunit;

namespace VeOps.Web.Tests;

/// <summary>Applicant Status downloads (#588): a file comes back, with the on-screen columns.</summary>
public class ApplicantStatusExportTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ApplicantStatusExportTests(WebAppFactory factory) => _factory = factory;

    [Theory]
    [InlineData("pending", "csv", "text/csv", "\"Candidate\",\"Team\",\"FRN\",\"Session\"")]
    [InlineData("recent", "csv", "text/csv", "\"Candidate\",\"Team\",\"Session\",\"Call sign\"")]
    [InlineData("pending", "md", "text/markdown", "Pending FCC grant")]
    public async Task Export_ReturnsAFile_WithTheTableColumns_IncludingTeamWhenSeveralAreVisible(string list, string format, string contentType, string expected)
    {
        using var client = _factory.CreateClientAs(VeOps.Core.Entities.UserRole.SystemAdmin);

        var response = await client.GetAsync($"/SessionManager/ApplicantStatus?handler=Export&list={list}&format={format}");

        Assert.True(response.IsSuccessStatusCode, $"status {(int)response.StatusCode}");
        Assert.StartsWith(contentType, response.Content.Headers.ContentType?.ToString());
        Assert.Contains("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains(expected, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Page_OffersBothDownloadsForBothTables()
    {
        using var client = _factory.CreateClientAs(VeOps.Core.Entities.UserRole.SystemAdmin);

        var body = await client.GetStringAsync("/SessionManager/ApplicantStatus");

        Assert.Matches(@"handler=Export[^""]*list=pending[^""]*format=csv|list=pending[^""]*format=csv[^""]*handler=Export", body);
        Assert.Matches(@"handler=Export[^""]*list=recent[^""]*format=md|list=recent[^""]*format=md[^""]*handler=Export", body);
    }
}
