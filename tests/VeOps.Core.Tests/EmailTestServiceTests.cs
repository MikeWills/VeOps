using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Email;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>The "Send test email" button on both email setups (#633).</summary>
public class EmailTestServiceTests
{
    private sealed class FakeEmailSender : IEmailSender
    {
        public List<(EmailCredentials Credentials, EmailMessage Message)> Sent { get; } = [];
        public Exception? ThrowOnSend { get; set; }

        public Task SendAsync(EmailCredentials credentials, EmailMessage message, CancellationToken cancellationToken)
        {
            if (ThrowOnSend is not null)
            {
                throw ThrowOnSend;
            }

            Sent.Add((credentials, message));
            return Task.CompletedTask;
        }
    }

    private readonly FakeEmailSender _sender = new();

    private readonly AppDbContext _db =
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private EmailTestService CreateService() =>
        new(_db, new SystemSettingsService(_db, TimeProvider.System), _sender, NullLogger<EmailTestService>.Instance);

    private async Task SeedSystemAsync(bool configured = true, bool testMode = false)
    {
        _db.SystemSettings.Add(new SystemSettings
        {
            Id = SystemSettingsService.SingletonId,
            SystemSmtpHost = configured ? "smtp.example.com" : null,
            SystemSmtpUsername = configured ? "noreply@example.com" : null,
            SystemSmtpPassword = "system-secret",
            TestModeEnabled = testMode,
            TestModeOverrideEmail = testMode ? "override@example.com" : null
        });
        await _db.SaveChangesAsync();
    }

    private async Task<Team> SeedTeamAsync(bool configured = true, bool withEmailSettings = true)
    {
        var team = new Team
        {
            Name = "Test team",
            ExamToolsTeamCode = "TEST",
            SmtpHost = configured ? "smtp.team.example" : null,
            SmtpUsername = configured ? "team-user" : null,
            SmtpPassword = "team-secret"
        };
        _db.Teams.Add(team);
        await _db.SaveChangesAsync();

        if (withEmailSettings)
        {
            _db.EmailSettings.Add(new EmailSettings
            {
                TeamId = team.Id,
                FromAddress = "exams@team.example",
                FromDisplayName = "Team exams",
                ReplyToAddress = "reply@team.example",
                PrivacyPolicyUrl = "https://team.example/privacy",
                AdminNotificationEmail = "lead@team.example",
                BccAddress = "watch@team.example"
            });
            await _db.SaveChangesAsync();
        }

        return team;
    }

    [Fact]
    public async Task System_SendsWithTheSystemLogin_ToTheGivenAddress()
    {
        await SeedSystemAsync();

        var result = await CreateService().SendSystemTestAsync("admin@example.com", CancellationToken.None);

        Assert.Equal(new EmailTestResult(EmailTestOutcome.Sent, "admin@example.com"), result);
        var (credentials, message) = Assert.Single(_sender.Sent);
        Assert.Equal("system-secret", credentials.Password);
        Assert.Equal("admin@example.com", message.ToAddress);
        // No From address saved: falls back to the username, as the password reset does.
        Assert.Equal("noreply@example.com", message.FromAddress);
    }

    [Fact]
    public async Task Team_SendsWithTheTeamsLoginAndFromAddress_AndNoBlindCopy()
    {
        await SeedSystemAsync();
        var team = await SeedTeamAsync();

        var result = await CreateService().SendTeamTestAsync(team, "admin@example.com", CancellationToken.None);

        Assert.Equal(EmailTestOutcome.Sent, result.Outcome);
        var (credentials, message) = Assert.Single(_sender.Sent);
        Assert.Equal("smtp.team.example", credentials.Host);
        Assert.Equal("team-secret", credentials.Password);
        Assert.Equal("exams@team.example", message.FromAddress);
        Assert.Equal("reply@team.example", message.ReplyToAddress);
        Assert.Null(message.BccAddress);
    }

    [Fact]
    public async Task System_ARejectedSend_ReportsTheMailServersOwnError()
    {
        await SeedSystemAsync();
        _sender.ThrowOnSend = new InvalidOperationException("Authentication failed");

        var result = await CreateService().SendSystemTestAsync("admin@example.com", CancellationToken.None);

        Assert.Equal(new EmailTestResult(EmailTestOutcome.Failed, "Authentication failed"), result);
    }

    /// <summary>The second is what production's mail server really did with a bad password: it hung up.</summary>
    [Fact]
    public async Task Team_ARejectedLogin_IsNamedAsOne()
    {
        await SeedSystemAsync();
        var team = await SeedTeamAsync();

        foreach (var error in new Exception[]
        {
            new MailKit.Security.AuthenticationException("535 detail"),
            new MailKit.Net.Smtp.SmtpProtocolException("The SMTP server has unexpectedly disconnected: Authentication failed")
        })
        {
            _sender.ThrowOnSend = error;
            var result = await CreateService().SendTeamTestAsync(team, "admin@example.com", CancellationToken.None);
            Assert.Equal(new EmailTestResult(EmailTestOutcome.Failed, EmailTestService.TeamLoginRejected), result);
        }
    }

    /// <summary>
    /// A Team Admin chooses the host, so telling "refused" from "timed out" from "answered with this
    /// banner" would let the button map the server's own network. All of them must read the same.
    /// </summary>
    [Fact]
    public async Task Team_ConnectionErrors_AllReadTheSame_AndQuoteNothing()
    {
        await SeedSystemAsync();
        var team = await SeedTeamAsync();

        foreach (var error in new Exception[]
        {
            new System.Net.Sockets.SocketException(10061),
            new TimeoutException("SMTP operation did not complete within 60s."),
            new MailKit.Net.Smtp.SmtpProtocolException("internal-service banner 1.2.3")
        })
        {
            _sender.ThrowOnSend = error;
            var result = await CreateService().SendTeamTestAsync(team, "admin@example.com", CancellationToken.None);
            Assert.Equal(new EmailTestResult(EmailTestOutcome.Failed, EmailTestService.TeamSendFailed), result);
        }
    }

    [Fact]
    public async Task ALongError_IsCut_SoItFitsInTheCookieThatCarriesIt()
    {
        await SeedSystemAsync();
        _sender.ThrowOnSend = new InvalidOperationException(new string('x', 5000));

        var result = await CreateService().SendSystemTestAsync("admin@example.com", CancellationToken.None);

        Assert.True(result.Detail!.Length <= 301);
    }

    [Fact]
    public async Task NotConfigured_SendsNothing()
    {
        await SeedSystemAsync(configured: false);
        var noSmtp = await SeedTeamAsync(configured: false);
        var noFromAddress = await SeedTeamAsync(withEmailSettings: false);
        var service = CreateService();

        Assert.Equal(EmailTestOutcome.NotConfigured, (await service.SendSystemTestAsync("a@example.com", CancellationToken.None)).Outcome);
        Assert.Equal(EmailTestOutcome.NotConfigured, (await service.SendTeamTestAsync(noSmtp, "a@example.com", CancellationToken.None)).Outcome);
        Assert.Equal(EmailTestOutcome.NotConfigured, (await service.SendTeamTestAsync(noFromAddress, "a@example.com", CancellationToken.None)).Outcome);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task AnAdminWithNoEmailAddress_IsTold()
    {
        await SeedSystemAsync();

        var result = await CreateService().SendSystemTestAsync(null, CancellationToken.None);

        Assert.Equal(EmailTestOutcome.NoRecipient, result.Outcome);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task InTestMode_ReportsTheOverrideAddress_BecauseThatIsWhereItWent()
    {
        await SeedSystemAsync(testMode: true);

        var result = await CreateService().SendSystemTestAsync("admin@example.com", CancellationToken.None);

        Assert.Equal(new EmailTestResult(EmailTestOutcome.SentToOverride, "override@example.com"), result);
    }
}
