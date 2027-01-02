using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// A stored mail password must never follow a change of server: the screens never show it, so an admin
/// pointing the host at their own server would otherwise be handed a secret they cannot read.
/// </summary>
public class SmtpPasswordReentryTests
{
    private const string Host = "smtp.mailgun.org";
    private const string Username = "postmaster@example.org";
    private const string Stored = "stored-secret";

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    /// <summary>Runs every case against both screens, which share the rule.</summary>
    private sealed class Setup(AppDbContext db, bool system)
    {
        private int _teamId;

        public async Task SeedAsync(string? host = Host, int? port = 587)
        {
            if (system)
            {
                var settings = await new SystemSettingsService(db, TimeProvider.System).GetAsync(CancellationToken.None);
                (settings.SystemSmtpHost, settings.SystemSmtpPort, settings.SystemSmtpUsername, settings.SystemSmtpPassword) =
                    (host, port, Username, Stored);
            }
            else
            {
                var team = new Team { Name = "Test", SmtpHost = host, SmtpPort = port, SmtpUsername = Username, SmtpPassword = Stored };
                db.Teams.Add(team);
                await db.SaveChangesAsync();
                _teamId = team.Id;
            }

            await db.SaveChangesAsync();
        }

        /// <summary>True when saved, false when refused for want of a password.</summary>
        public async Task<bool> SaveAsync(string? host, int? port, string? username, string? password)
        {
            if (system)
            {
                var result = await new SystemSettingsService(db, TimeProvider.System).UpdateSystemEmailAsync(
                    host, port, username, password, true, "from@example.org", null, 1, CancellationToken.None);
                Assert.True(result is SystemSettingsActionResult.Success or SystemSettingsActionResult.SmtpPasswordRequired);
                return result == SystemSettingsActionResult.Success;
            }

            var teamResult = await new TeamSettingsService(db, TimeProvider.System, NullLogger<TeamSettingsService>.Instance).UpdateSmtpAsync(
                _teamId, host, port, username, password, 1, CancellationToken.None);
            Assert.True(teamResult is TeamActionResult.Success or TeamActionResult.SmtpPasswordRequired);
            return teamResult == TeamActionResult.Success;
        }

        public async Task<(string? Host, string? Password)> ReadAsync()
        {
            db.ChangeTracker.Clear();
            if (system)
            {
                var settings = await db.SystemSettings.SingleAsync();
                return (settings.SystemSmtpHost, settings.SystemSmtpPassword);
            }

            var team = await db.Teams.SingleAsync();
            return (team.SmtpHost, team.SmtpPassword);
        }
    }

    [Theory]
    [InlineData(false, "mail.attacker.example", 587, Username)]
    [InlineData(false, Host, 2525, Username)]
    [InlineData(false, Host, 587, "someone@example.org")]
    [InlineData(true, "mail.attacker.example", 587, Username)]
    [InlineData(true, Host, 2525, Username)]
    [InlineData(true, Host, 587, "someone@example.org")]
    public async Task ChangedLogin_BlankPassword_IsRefusedAndNothingChanges(bool system, string host, int port, string username)
    {
        await using var db = CreateContext();
        var setup = new Setup(db, system);
        await setup.SeedAsync();

        Assert.False(await setup.SaveAsync(host, port, username, null));

        Assert.Equal((Host, Stored), await setup.ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedLogin_WithPassword_IsSaved(bool system)
    {
        await using var db = CreateContext();
        var setup = new Setup(db, system);
        await setup.SeedAsync();

        Assert.True(await setup.SaveAsync("smtp.new.example", 587, Username, "new-secret"));

        Assert.Equal(("smtp.new.example", "new-secret"), await setup.ReadAsync());
    }

    /// <summary>Case, stray spaces, and a blank port that means 587 are all the same login.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameLogin_BlankPassword_KeepsTheStoredOne(bool system)
    {
        await using var db = CreateContext();
        var setup = new Setup(db, system);
        await setup.SeedAsync();

        Assert.True(await setup.SaveAsync(" SMTP.Mailgun.org ", null, $" {Username} ", null));

        Assert.Equal(Stored, (await setup.ReadAsync()).Password);
    }

    /// <summary>The way around a simple comparison: blank the server, save, then enter a different one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingTheServer_ForgetsThePassword_SoATwoStepChangeCannotCarryIt(bool system)
    {
        await using var db = CreateContext();
        var setup = new Setup(db, system);
        await setup.SeedAsync();

        Assert.True(await setup.SaveAsync(null, null, null, null));
        Assert.Null((await setup.ReadAsync()).Password);
    }

    /// <summary>Rows cleared before this rule existed can still hold a password with no server.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PasswordLeftOverFromAnEarlierClear_IsNotReused(bool system)
    {
        await using var db = CreateContext();
        var setup = new Setup(db, system);
        await setup.SeedAsync(host: null, port: null);

        Assert.False(await setup.SaveAsync("mail.attacker.example", 587, Username, null));
    }
}
