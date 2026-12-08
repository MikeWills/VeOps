using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Booking;
using VeOps.Core.Entities;
using VeOps.Core.Jobs;

namespace VeOps.Worker.Tests;

/// <summary>
/// <see cref="BookingExpiryJob"/> — the tick that expires booking requests whose every offered time
/// has passed (#580). Driven against real SQLite through the same harness as every other job.
/// </summary>
public class BookingExpiryJobTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private static async Task<WorkerTickHarness> CreateHarnessAsync() =>
        await WorkerTickHarness.CreateAsync(services =>
        {
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
            services.AddScoped<JobRunHistoryLogger>();
            services.AddScoped<BookingExpiryService>();
        });

    private static BookingExpiryJob CreateJob(WorkerTickHarness harness) =>
        new(harness.ScopeFactory, harness.Configuration, Quiet.Logger<BookingExpiryJob>());

    private static async Task SeedAsync(WorkerTickHarness harness, Team team, string email, params DateTime[] starts)
    {
        await using var db = harness.NewContext();
        var request = new BookingRequest
        {
            TeamId = team.Id, CandidateName = "Pat", Email = email, Levels = ExamLevels.Technician, CreatedUtc = Now.AddDays(-5)
        };
        foreach (var s in starts)
        {
            request.Slots.Add(new BookingRequestSlot { StartUtc = s, EndUtc = s.AddMinutes(30) });
        }

        db.BookingRequests.Add(request);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task APastRequestExpires_AFutureOneStays_AndASecondTickChangesNothing()
    {
        var harness = await CreateHarnessAsync();
        await using var _ = harness;
        var team = await harness.SeedTeamAsync("TESTTEAM");
        await SeedAsync(harness, team, "past@example.org", Now.AddDays(-1));
        await SeedAsync(harness, team, "future@example.org", Now.AddDays(-1), Now.AddDays(2));
        var job = CreateJob(harness);

        await job.RunTickAsync(CancellationToken.None);
        await job.RunTickAsync(CancellationToken.None);

        await using var db = harness.NewContext();
        var requests = await db.BookingRequests.Include(r => r.Slots).ToListAsync();
        Assert.Equal(BookingStatus.Expired, requests.Single(r => r.Email == "past@example.org").Status);
        Assert.Equal(BookingStatus.Pending, requests.Single(r => r.Email == "future@example.org").Status);
        Assert.Single(await db.AuditLogs.Where(a => a.Action == "BookingRequestExpired").ToListAsync());
    }
}
