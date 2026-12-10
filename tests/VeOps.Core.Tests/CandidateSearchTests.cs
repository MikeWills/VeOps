using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Finding a candidate by what the person at the other end of the phone says: part of a name, an email
/// address, or an FRN. There is no phone number on a candidate, so that is not searched.
/// </summary>
public class CandidateSearchTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<AppDbContext> SeedAsync()
    {
        var db = CreateContext();
        var vec = new Vec { Name = "ARRL" };
        var user = new User { Name = "Sys", Email = "s@localhost", Role = UserRole.SystemAdmin };
        var session = new Session
        {
            ExamToolsSessionId = "s1", Title = "Session", ScheduledStartUtc = Now, DurationMinutes = 60, Vec = vec, TeamId = 1,
            FeeConfiguration = new FeeConfiguration
            {
                Vec = vec, EffectiveDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                FeeCollectionEnabled = true, ExamFeeAmount = 15m, CreatedByUser = user, CreatedUtc = Now
            },
            Status = SessionStatus.Active, CreatedUtc = Now
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        db.Candidates.AddRange(
            new Candidate { ExamToolsApplicantId = "a1", SessionId = session.Id, Name = "Roana Glory", Email = "roana@example.org", Frn = "0031234567", DateRegisteredUtc = Now },
            new Candidate { ExamToolsApplicantId = "a2", SessionId = session.Id, Name = "Sam Vimes", Email = "vimes@watch.example", Frn = "0039999999", DateRegisteredUtc = Now },
            new Candidate { ExamToolsApplicantId = "a3", SessionId = session.Id, Name = null, Email = null, Frn = null, DateRegisteredUtc = Now });
        await db.SaveChangesAsync();
        return db;
    }

    private static async Task<List<string?>> NamesAsync(AppDbContext db, string? term) =>
        await db.Candidates.MatchingSearch(term).OrderBy(c => c.Id).Select(c => c.Name).ToListAsync();

    [Theory]
    [InlineData("glory")]
    [InlineData("ROANA GL")]
    [InlineData("roana@example")]
    [InlineData("0031234567")]
    [InlineData("1234567")]
    [InlineData("  glory  ")]
    public async Task AFragmentOfNameEmailOrFrn_FindsThePerson_IgnoringCaseAndEdgeSpaces(string term)
    {
        using var db = await SeedAsync();

        Assert.Equal(["Roana Glory"], await NamesAsync(db, term));
    }

    [Fact]
    public async Task AFrnTypedWithSeparators_StillMatches()
    {
        using var db = await SeedAsync();

        Assert.Equal(["Roana Glory"], await NamesAsync(db, "003-123-4567"));
    }

    [Fact]
    public async Task ASharedFragment_FindsEveryoneWhoHasIt()
    {
        using var db = await SeedAsync();

        Assert.Equal(["Roana Glory", "Sam Vimes"], await NamesAsync(db, "example"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankSearch_FindsNobody_ratherThanEveryone(string? term)
    {
        using var db = await SeedAsync();

        Assert.Empty(await NamesAsync(db, term));
    }

    [Fact]
    public async Task APurgedCandidate_WithNoNameOrEmail_IsNeverAMatch()
    {
        using var db = await SeedAsync();

        Assert.DoesNotContain(null, await NamesAsync(db, "a"));
    }
}
