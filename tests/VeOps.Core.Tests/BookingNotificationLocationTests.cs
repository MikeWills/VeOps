using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Email;
using VeOps.Core.Entities;
using VeOps.Core.Integrations;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The booking emails say plainly whether a time is online or in person (#575), and the notice to
/// staff goes to the leads who run that kind of time, not any lead whose hours happen to overlap.
/// </summary>
public class BookingNotificationLocationTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1100 = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTime(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class RecordingSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];

        public Task SendAsync(EmailCredentials credentials, EmailMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed record Setup(SqliteConnection C, AppDbContext Db, Team Team, User OnlineLead, User HallLead, TeamLocation Hall, RecordingSender Sender)
        : IAsyncDisposable
    {
        public BookingNotificationService Service => new(
            Db, Sender, new TeamIntegrationState(NullLogger<TeamIntegrationState>.Instance), new FixedTime(Now),
            Options.Create(new AppOptions { PublicBaseUrl = "https://ve.example.org" }),
            NullLogger<BookingNotificationService>.Instance);
        public ValueTask DisposeAsync() => C.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync()
    {
        var c = new SqliteConnection("DataSource=:memory:");
        await c.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(c).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA", SmtpHost = "smtp.example.org", SmtpUsername = "user" };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        db.EmailSettings.Add(new EmailSettings
        {
            TeamId = team.Id, FromAddress = "from@example.org", FromDisplayName = "VE Team", ReplyToAddress = "reply@example.org",
            PrivacyPolicyUrl = "https://example.org/privacy", AdminNotificationEmail = "admin@example.org"
        });
        User Make(string n) => new() { Name = n, UserName = n, Email = $"{n}@example.org", Role = UserRole.SessionManager };
        var online = Make("online");
        var hallLead = Make("halllead");
        db.Users.AddRange(online, hallLead);
        await db.SaveChangesAsync();
        db.UserTeams.AddRange(
            new UserTeam { UserId = online.Id, TeamId = team.Id, CreatedUtc = Now },
            new UserTeam { UserId = hallLead.Id, TeamId = team.Id, CreatedUtc = Now });
        var hall = new TeamLocation
        {
            TeamId = team.Id, ExamToolsLocationId = "h", Name = "Fire hall", Address = "100 East Main Street", City = "Mankato", State = "MN"
        };
        db.TeamLocations.Add(hall);
        await db.SaveChangesAsync();
        db.AvailabilityWindows.AddRange(
            new AvailabilityWindow
            {
                TeamId = team.Id, LeadUserId = online.Id, Date = new DateOnly(2026, 12, 15),
                StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
            },
            new AvailabilityWindow
            {
                TeamId = team.Id, LeadUserId = hallLead.Id, Date = new DateOnly(2026, 12, 15),
                StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0), TeamLocationId = hall.Id
            });
        await db.SaveChangesAsync();
        return new Setup(c, db, team, online, hallLead, hall, new RecordingSender());
    }

    private static async Task<BookingRequest> AddAsync(Setup s, int? location, BookingStatus status = BookingStatus.Pending)
    {
        var request = new BookingRequest
        {
            TeamId = s.Team.Id, CandidateName = "Pat", Email = "pat@example.org", Levels = ExamLevels.Technician,
            CreatedUtc = Now.AddMinutes(-5), Status = status, DecidedUtc = status == BookingStatus.Pending ? null : Now.AddMinutes(-1)
        };
        request.Slots.Add(new BookingRequestSlot
        {
            StartUtc = T1100, EndUtc = T1100.AddMinutes(30), TeamLocationId = location,
            Status = status == BookingStatus.Approved ? BookingSlotStatus.Approved : BookingSlotStatus.Open
        });
        s.Db.BookingRequests.Add(request);
        await s.Db.SaveChangesAsync();
        return request;
    }

    [Fact]
    public async Task TheReceipt_SaysAnOnlineTimeIsOnline()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, null);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        var receipt = s.Sender.Sent.Single(m => m.ToAddress == "pat@example.org");
        Assert.Contains("online", receipt.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Fire hall", receipt.HtmlBody);
    }

    [Fact]
    public async Task TheReceipt_NamesTheInPersonPlaceAndItsAddress()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.Hall.Id);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        var receipt = s.Sender.Sent.Single(m => m.ToAddress == "pat@example.org");
        Assert.Contains("in person", receipt.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Fire hall", receipt.HtmlBody);
        Assert.Contains("100 East Main Street", receipt.HtmlBody);
    }

    [Fact]
    public async Task TheApprovedEmail_SaysWhereToGo()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.Hall.Id, BookingStatus.Approved);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        var approved = s.Sender.Sent.Single(m => m.Subject.Contains("approved"));
        Assert.Contains("Fire hall", approved.HtmlBody);
    }

    [Fact]
    public async Task AnInPersonRequest_GoesToTheLeadsAtThatPlace_NotTheOnlineLead()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.Hall.Id);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        var recipients = s.Sender.Sent.Select(m => m.ToAddress).ToList();
        Assert.Contains("halllead@example.org", recipients);
        Assert.DoesNotContain("online@example.org", recipients);
    }

    [Fact]
    public async Task AnOnlineRequest_GoesToTheOnlineLead_NotTheHallLead()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, null);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        var recipients = s.Sender.Sent.Select(m => m.ToAddress).ToList();
        Assert.Contains("online@example.org", recipients);
        Assert.DoesNotContain("halllead@example.org", recipients);
    }
}
