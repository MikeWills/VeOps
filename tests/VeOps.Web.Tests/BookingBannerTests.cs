using System.Net;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>A pending booking request shows on the Sessions page and as a banner on other pages (#580, PR 4a).</summary>
public class BookingBannerTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public BookingBannerTests(WebAppFactory factory) => _factory = factory;

    [Fact]
    public async Task APendingRequest_ShowsInTheSessionsList_AndAsABannerElsewhere_ThenNeither_OnceDecided()
    {
        int requestId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var start = DateTime.UtcNow.AddDays(3);
            var request = new BookingRequest
            {
                TeamId = _factory.Seeded.TeamId, CandidateName = "Banner Candidate", Email = "banner@example.org",
                Levels = ExamLevels.Technician, CreatedUtc = DateTime.UtcNow,
                Slots = { new BookingRequestSlot { StartUtc = start, EndUtc = start.AddMinutes(30) } }
            };
            db.BookingRequests.Add(request);
            await db.SaveChangesAsync();
            requestId = request.Id;
        }

        using var client = _factory.CreateClientAs(UserRole.SystemAdmin);
        var sessions = await client.GetStringAsync("/SessionManager");
        var other = await client.GetStringAsync("/SessionManager/Availability");

        Assert.Contains("Banner Candidate", sessions);
        Assert.Contains("booking request is waiting", other);
        Assert.DoesNotContain("Banner Candidate", other);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.BookingRequests.FindAsync(requestId);
            saved!.Status = BookingStatus.Declined;
            await db.SaveChangesAsync();
        }

        var after = await client.GetStringAsync("/SessionManager");
        Assert.DoesNotContain("Banner Candidate", after);
        Assert.DoesNotContain("booking request is waiting", after);
    }
}
