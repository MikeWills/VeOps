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
/// The four booking emails (#580, PR 4b): receipt, notice to staff, approved, declined. Real SQLite.
/// Rules worth pinning: a candidate approved is never also told "declined", a request decided before
/// its receipt went out gets the decision only, an Expired request sends nothing, nothing goes out
/// while email is unconfigured or muted (and the markers stay null so it is retried), and old requests
/// are never swept up when email is first configured.
/// </summary>
public class BookingNotificationServiceTests
{
    // 2026-12-10 12:00 UTC = 7:00 AM Eastern. Window Dec 15 11:00-13:00 ET.
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1100 = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class RecordingSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public HashSet<string> FailFor { get; } = [];

        public Task SendAsync(EmailCredentials credentials, EmailMessage message, CancellationToken cancellationToken)
        {
            if (FailFor.Contains(message.ToAddress))
            {
                throw new InvalidOperationException("smtp refused");
            }

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required Team Team { get; init; }
        public required User Lead { get; init; }
        public required User Manager { get; init; }
        public RecordingSender Sender { get; } = new();
        public BookingNotificationService Service => new(
            Db, Sender, new TeamIntegrationState(NullLogger<TeamIntegrationState>.Instance), new FixedTimeProvider(Now),
            Options.Create(new AppOptions { PublicBaseUrl = "https://ve.example.org" }),
            NullLogger<BookingNotificationService>.Instance);
        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public async Task<BookingRequest> AddRequestAsync(
            string email = "pat@example.org", BookingStatus status = BookingStatus.Pending, DateTime? created = null,
            DateTime? decidedUtc = null, params DateTime[] starts)
        {
            var request = new BookingRequest
            {
                TeamId = Team.Id, CandidateName = "Pat Example", Email = email, Levels = ExamLevels.Technician,
                CreatedUtc = created ?? Now.AddMinutes(-5), Status = status, DecidedUtc = decidedUtc
            };
            foreach (var s in starts.Length == 0 ? [T1100] : starts)
            {
                request.Slots.Add(new BookingRequestSlot { StartUtc = s, EndUtc = s.AddMinutes(30) });
            }

            Db.BookingRequests.Add(request);
            await Db.SaveChangesAsync();
            return request;
        }

        public async Task<BookingRequest> ReloadAsync(int id)
        {
            Db.ChangeTracker.Clear();
            return await Db.BookingRequests.Include(r => r.Slots).SingleAsync(r => r.Id == id);
        }
    }

    private static async Task<Fixture> CreateAsync(bool emailConfigured = true)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team
        {
            Name = "TEAMA",
            SmtpHost = emailConfigured ? "smtp.example.org" : null,
            SmtpUsername = emailConfigured ? "user" : null
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        db.EmailSettings.Add(new EmailSettings
        {
            TeamId = team.Id, FromAddress = "from@example.org", FromDisplayName = "VE Team",
            ReplyToAddress = "reply@example.org", PrivacyPolicyUrl = "https://example.org/privacy",
            AdminNotificationEmail = "admin@example.org", BccAddress = "watch@example.org"
        });
        var manager = new User { Name = "Manager", UserName = "mgr", Email = "manager@example.org", Role = UserRole.SessionManager };
        db.Users.Add(manager);
        await db.SaveChangesAsync();
        var lead = new User { Name = "Lead", UserName = "lead", Email = "lead@example.org", Role = UserRole.TeamLead, ManagedByUserId = manager.Id };
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        db.UserTeams.AddRange(
            new UserTeam { UserId = manager.Id, TeamId = team.Id, CreatedUtc = Now },
            new UserTeam { UserId = lead.Id, TeamId = team.Id, CreatedUtc = Now });
        db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = team.Id, LeadUserId = lead.Id, Date = new DateOnly(2026, 12, 15),
            StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
        });
        await db.SaveChangesAsync();
        return new Fixture { Connection = connection, Db = db, Team = team, Lead = lead, Manager = manager };
    }

    [Fact]
    public async Task APendingRequest_GetsOneReceipt_ListingItsTimes_AndNeverASecond()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync(starts: [T1100, T1100.AddDays(1)]);

        await f.Service.RunAsync(f.Team, CancellationToken.None);
        await f.Service.RunAsync(f.Team, CancellationToken.None);

        var receipts = f.Sender.Sent.Where(m => m.ToAddress == "pat@example.org").ToList();
        var receipt = Assert.Single(receipts);
        Assert.Contains("got your request", receipt.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("11:00 AM ET", receipt.HtmlBody);
        Assert.Equal("reply@example.org", receipt.ReplyToAddress);
        Assert.Equal("watch@example.org", receipt.BccAddress); // candidate-facing mail carries the team's monitoring copy
        Assert.NotNull((await f.ReloadAsync(request.Id)).ReceiptSentUtc);
    }

    [Fact]
    public async Task TheLeadCoveringTheTime_AndTheirSessionManager_AreTold_OncePerPerson_WithAReviewLink()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);
        await f.Service.RunAsync(f.Team, CancellationToken.None);

        var notices = f.Sender.Sent.Where(m => m.ToAddress is "lead@example.org" or "manager@example.org").ToList();
        Assert.Equal(2, notices.Count);
        Assert.All(notices, m => Assert.Contains("https://ve.example.org/SessionManager", m.HtmlBody));
        Assert.All(notices, m => Assert.Null(m.BccAddress)); // internal mail never carries the candidate-facing monitoring copy
        Assert.DoesNotContain(f.Sender.Sent, m => m.ToAddress == "admin@example.org");
        Assert.NotNull((await f.ReloadAsync(request.Id)).StaffNoticeSentUtc);
    }

    [Fact]
    public async Task WhenNoLeadCoversAnyOfTheTimes_TheTeamsManagersAreToldInstead()
    {
        await using var f = await CreateAsync();
        f.Db.AvailabilityWindows.RemoveRange(await f.Db.AvailabilityWindows.ToListAsync());
        await f.Db.SaveChangesAsync();
        await f.AddRequestAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.Contains(f.Sender.Sent, m => m.ToAddress == "manager@example.org");
        Assert.DoesNotContain(f.Sender.Sent, m => m.ToAddress == "lead@example.org");
    }

    [Fact]
    public async Task AnApprovedRequest_GetsOneApprovedEmail_NamingTheApprovedTime_AndNothingAboutTheOthers()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync(
            status: BookingStatus.Approved, decidedUtc: Now.AddMinutes(-1), starts: [T1100, T1100.AddDays(1)]);
        // Receipt already went out when it was pending.
        request.ReceiptSentUtc = Now.AddMinutes(-4);
        request.StaffNoticeSentUtc = Now.AddMinutes(-4);
        request.Slots.OrderBy(s => s.StartUtc).First().Status = BookingSlotStatus.Approved;
        request.Slots.OrderBy(s => s.StartUtc).Last().Status = BookingSlotStatus.Superseded;
        await f.Db.SaveChangesAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);
        await f.Service.RunAsync(f.Team, CancellationToken.None);

        var mail = Assert.Single(f.Sender.Sent);
        Assert.Equal("pat@example.org", mail.ToAddress);
        Assert.Contains("approved", mail.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Tuesday, December 15", mail.HtmlBody);
        Assert.DoesNotContain("December 16", mail.HtmlBody);
        Assert.NotNull((await f.ReloadAsync(request.Id)).DecisionEmailSentUtc);
    }

    [Fact]
    public async Task ADeclinedRequest_GetsADeclineEmail()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync(status: BookingStatus.Declined, decidedUtc: Now.AddMinutes(-1));
        request.ReceiptSentUtc = Now; request.StaffNoticeSentUtc = Now;
        await f.Db.SaveChangesAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        var mail = Assert.Single(f.Sender.Sent);
        Assert.Contains("unable", mail.Subject, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnExpiredRequest_SendsNothing()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync(status: BookingStatus.Expired, decidedUtc: Now.AddMinutes(-1));

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.Empty(f.Sender.Sent);
        Assert.Null((await f.ReloadAsync(request.Id)).DecisionEmailSentUtc);
    }

    [Fact]
    public async Task ARequestDecidedBeforeItsReceiptWentOut_GetsTheDecisionOnly()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync(status: BookingStatus.Declined, decidedUtc: Now.AddMinutes(-1));

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        var toCandidate = f.Sender.Sent.Where(m => m.ToAddress == "pat@example.org").ToList();
        Assert.Single(toCandidate);
        Assert.Contains("unable", toCandidate[0].Subject, StringComparison.OrdinalIgnoreCase);
        // And no staff notice for something already decided.
        Assert.DoesNotContain(f.Sender.Sent, m => m.ToAddress == "lead@example.org");
        Assert.NotNull((await f.ReloadAsync(request.Id)).ReceiptSentUtc); // stamped so it is not reconsidered
    }

    [Fact]
    public async Task WithEmailUnconfigured_NothingIsSent_AndNothingIsStamped_SoItIsRetriedLater()
    {
        await using var f = await CreateAsync(emailConfigured: false);
        var request = await f.AddRequestAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.Empty(f.Sender.Sent);
        var saved = await f.ReloadAsync(request.Id);
        Assert.Null(saved.ReceiptSentUtc);
        Assert.Null(saved.StaffNoticeSentUtc);
    }

    [Fact]
    public async Task AMutedTeam_SendsNothing()
    {
        await using var f = await CreateAsync();
        f.Team.IntegrationOverridesEnabled = true;
        f.Team.EmailEnabled = false;
        await f.Db.SaveChangesAsync();
        await f.AddRequestAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.Empty(f.Sender.Sent);
    }

    [Fact]
    public async Task ARequestOlderThanAWeek_IsNotSweptUp_WhenEmailIsFirstConfigured()
    {
        await using var f = await CreateAsync();
        var old = await f.AddRequestAsync(created: Now.AddDays(-30));
        var oldDecided = await f.AddRequestAsync(email: "old2@example.org", status: BookingStatus.Approved,
            created: Now.AddDays(-30), decidedUtc: Now.AddDays(-20));

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.Empty(f.Sender.Sent);
        Assert.Null((await f.ReloadAsync(old.Id)).ReceiptSentUtc);
        Assert.Null((await f.ReloadAsync(oldDecided.Id)).DecisionEmailSentUtc);
    }

    [Fact]
    public async Task OneFailedSend_DoesNotStopTheRest_AndLeavesItsOwnMarkerForARetry()
    {
        await using var f = await CreateAsync();
        var bad = await f.AddRequestAsync(email: "bad@example.org");
        var good = await f.AddRequestAsync(email: "good@example.org");
        f.Sender.FailFor.Add("bad@example.org");

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.Null((await f.ReloadAsync(bad.Id)).ReceiptSentUtc);
        Assert.NotNull((await f.ReloadAsync(good.Id)).ReceiptSentUtc);

        f.Sender.FailFor.Clear();
        await f.Service.RunAsync(f.Team, CancellationToken.None);
        Assert.NotNull((await f.ReloadAsync(bad.Id)).ReceiptSentUtc);
    }

    [Fact]
    public async Task ACandidatesNameIsNeverPutInMailToAnUnverifiedAddress()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync();
        request.CandidateName = "Your account is locked, call 555-0100";
        await f.Db.SaveChangesAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        // Nobody has proven they own the address, so nothing the submitter typed goes to it.
        Assert.DoesNotContain(f.Sender.Sent.Where(m => m.ToAddress == "pat@example.org"), m => m.HtmlBody.Contains("555-0100"));
        // Staff, who know the people involved, still see the name.
        Assert.Contains(f.Sender.Sent.Where(m => m.ToAddress == "lead@example.org"), m => m.HtmlBody.Contains("555-0100"));
    }

    [Fact]
    public async Task ALeadWhoLeftTheTeam_AndAManagerNotOnTheTeam_AreNotEmailed()
    {
        await using var f = await CreateAsync();
        f.Db.UserTeams.RemoveRange(await f.Db.UserTeams.Where(ut => ut.UserId == f.Lead.Id || ut.UserId == f.Manager.Id).ToListAsync());
        await f.Db.SaveChangesAsync();
        var admin = new User { Name = "Admin", UserName = "adm", Email = "teamadmin@example.org", Role = UserRole.TeamAdmin };
        f.Db.Users.Add(admin);
        await f.Db.SaveChangesAsync();
        f.Db.UserTeams.Add(new UserTeam { UserId = admin.Id, TeamId = f.Team.Id, CreatedUtc = Now });
        await f.Db.SaveChangesAsync();
        await f.AddRequestAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.DoesNotContain(f.Sender.Sent, m => m.ToAddress is "lead@example.org" or "manager@example.org");
        // With nobody valid covering it, the current team admins hear instead.
        Assert.Contains(f.Sender.Sent, m => m.ToAddress == "teamadmin@example.org");
    }

    [Fact]
    public async Task ALockedOutLead_IsNotEmailed()
    {
        await using var f = await CreateAsync();
        var lead = await f.Db.Users.SingleAsync(u => u.Id == f.Lead.Id);
        lead.LockoutEnd = DateTimeOffset.MaxValue; // how the app deactivates a user
        await f.Db.SaveChangesAsync();
        await f.AddRequestAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.DoesNotContain(f.Sender.Sent, m => m.ToAddress == "lead@example.org");
        Assert.Contains(f.Sender.Sent, m => m.ToAddress == "manager@example.org"); // fallback to team managers
    }

    [Fact]
    public async Task TheHtmlIsEscaped_SoACandidatesNameCannotInjectMarkup()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync();
        request.CandidateName = "<script>alert(1)</script>";
        await f.Db.SaveChangesAsync();

        await f.Service.RunAsync(f.Team, CancellationToken.None);

        Assert.DoesNotContain(f.Sender.Sent, m => m.HtmlBody.Contains("<script>"));
    }
}
