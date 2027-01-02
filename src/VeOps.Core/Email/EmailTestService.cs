using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Email;

/// <summary>
/// The "Send test email" button on both email setups: the deployment-wide System Email and each
/// team's SMTP (#633). Sends one message with the <b>saved</b> settings and reports what happened.
///
/// <para><b>Why it exists.</b> A rejected SMTP login is invisible from the screens that set it.
/// Password reset hides send failures on purpose (see PasswordResetService), and candidate mail goes
/// out from a background job, so a wrong password was only ever in the server log.</para>
///
/// <para><b>System Email shows the mail server's own error; a team's SMTP shows a fixed message.</b>
/// Only a SystemAdmin sees the first. A Team Admin picks the host for the second, and
/// <c>TeamSettingsService.IsAcceptableSmtpHost</c> does not resolve DNS names, so a name pointing inside
/// the network can be saved. Telling "refused" from "timed out", or quoting what answered, would turn the
/// button into a probe of that network. The full error is always in the server log.</para>
///
/// <para>Callers pass the signed-in admin's own address, never one typed into the form, so the
/// button cannot be used to mail anyone else.</para>
/// </summary>
public class EmailTestService(
    AppDbContext dbContext,
    SystemSettingsService systemSettingsService,
    IEmailSender emailSender,
    ILogger<EmailTestService> logger)
{
    /// <summary>The result travels in a cookie (TempData), and some TLS errors run to many lines.</summary>
    private const int MaxErrorLength = 300;

    public const string TeamLoginRejected = "The mail server rejected the username or password.";

    public const string TeamSendFailed =
        "The message could not be sent. Check the host, port and From address, or ask a System Admin to check the server log.";

    public async Task<EmailTestResult> SendSystemTestAsync(string? toAddress, CancellationToken cancellationToken)
    {
        var settings = await systemSettingsService.GetAsync(cancellationToken);
        if (!settings.IsSystemEmailConfigured)
        {
            return new EmailTestResult(EmailTestOutcome.NotConfigured);
        }

        // The same From fallbacks the real system mail uses, so a pass here means a reset will send.
        var from = settings.SystemSmtpFromAddress ?? settings.SystemSmtpUsername!;
        return await SendAsync(settings, settings.ToSystemEmailCredentials(), toAddress,
            from, settings.SystemSmtpFromDisplayName ?? "VE Ops", from, "System Email", isTeam: false, cancellationToken);
    }

    /// <summary>
    /// Deliberately ignores the team's email mute switch. Muting stops mail to candidates and VEs; this
    /// goes only to the admin who pressed the button, and checking the login before unmuting is the
    /// safest time to do it.
    /// </summary>
    public async Task<EmailTestResult> SendTeamTestAsync(Team team, string? toAddress, CancellationToken cancellationToken)
    {
        var emailSettings = await dbContext.EmailSettings.AsNoTracking()
            .FirstOrDefaultAsync(e => e.TeamId == team.Id, cancellationToken);
        if (!team.IsEmailConfigured || emailSettings is null)
        {
            return new EmailTestResult(EmailTestOutcome.NotConfigured);
        }

        var settings = await systemSettingsService.GetAsync(cancellationToken);
        return await SendAsync(settings, team.ToEmailCredentials(), toAddress,
            emailSettings.FromAddress, emailSettings.FromDisplayName, emailSettings.ReplyToAddress, team.Name, isTeam: true, cancellationToken);
    }

    private async Task<EmailTestResult> SendAsync(
        SystemSettings settings, EmailCredentials credentials, string? toAddress,
        string fromAddress, string? fromDisplayName, string replyToAddress, string setupName, bool isTeam,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(toAddress))
        {
            return new EmailTestResult(EmailTestOutcome.NoRecipient);
        }

        var message = new EmailMessage(
            ToAddress: toAddress,
            FromAddress: fromAddress,
            FromDisplayName: fromDisplayName,
            ReplyToAddress: replyToAddress,
            Subject: "VE Ops test email",
            HtmlBody: $"<p>This is a test from VE Ops. The email settings for <strong>{System.Net.WebUtility.HtmlEncode(setupName)}</strong> work.</p>");

        try
        {
            await emailSender.SendAsync(credentials, message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Test email failed to send for team {TeamId} (0 = System Email)", credentials.TeamId);
            return new EmailTestResult(EmailTestOutcome.Failed, isTeam ? DescribeForTeam(ex) : Shorten(ex.Message));
        }

        // The sender does the redirect itself; asking the same rule here keeps the page from naming an
        // inbox the message never reached.
        var (delivered, redirected) = TestModeEmailRedirector.Apply(message, settings.TestModeEnabled, settings.TestModeOverrideEmail);
        return new EmailTestResult(redirected ? EmailTestOutcome.SentToOverride : EmailTestOutcome.Sent, delivered.ToAddress);
    }

    /// <summary>
    /// Some servers answer a bad password by hanging up, which MailKit reports as a protocol error
    /// rather than an AuthenticationException (seen live 2026-12-31) — hence the text check.
    /// </summary>
    private static string DescribeForTeam(Exception ex) =>
        ex is AuthenticationException
        || (ex is SmtpProtocolException && ex.Message.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase))
            ? TeamLoginRejected
            : TeamSendFailed;

    private static string Shorten(string error) =>
        error.Length > MaxErrorLength ? error[..MaxErrorLength] + "…" : error;
}

public enum EmailTestOutcome
{
    Sent,

    /// <summary>Test mode is on, so the message went to the override address.</summary>
    SentToOverride,
    NotConfigured,
    NoRecipient,
    Failed
}

/// <param name="Detail">The address it went to, or why it failed.</param>
public record EmailTestResult(EmailTestOutcome Outcome, string? Detail = null);
