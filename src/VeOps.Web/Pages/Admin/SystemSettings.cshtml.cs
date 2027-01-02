using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using VeOps.Core.Admin;
using VeOps.Core.Email;
using VeOps.Core.Entities;

namespace VeOps.Web.Pages.Admin;

/// <summary>Phase 9c: deployment-wide settings (PII retention window, ULS polling intervals) — SystemAdmin only.</summary>
[Authorize(Roles = RoleGroups.SystemAdminOnly)]
public class SystemSettingsModel(
    UserManager<User> userManager, SystemSettingsService systemSettingsService, EmailTestService emailTestService) : PageModel
{
    /// <summary>The tab asked for (<c>?tab=</c>, or the hidden field every form carries so a save comes back to it).</summary>
    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    public static readonly string[] TabKeys = ["email", "schedule", "retention", "banner"];

    /// <summary>The tab to show: the one asked for, or Email when none or an unknown one was.</summary>
    public string ActiveTab => TabKeys.Contains(Tab, StringComparer.OrdinalIgnoreCase) ? Tab!.ToLowerInvariant() : TabKeys[0];

    public int? PiiRetentionWindowDays { get; private set; }
    public int UlsWatcherIntervalHours { get; private set; }
    public int UlsWatcherStartHourEt { get; private set; }
    public int SessionIngestionIntervalMinutes { get; private set; }

    /// <summary>Years a VE may be inactive before the purge clears their contact details. Null = off (#313).</summary>
    public int? VeContactRetentionYears { get; private set; }

    /// <summary>Days of audit history to keep. Null = keep forever, and that is the default (#86).</summary>
    public int? AuditLogRetentionDays { get; private set; }

    /// <summary>Days of job-run history to keep. Null = keep forever, and that is the default (#296).</summary>
    public int? JobRunHistoryRetentionDays { get; private set; }

    public int? VecSubmissionArchiveRetentionDays { get; private set; }
    public bool TestModeEnabled { get; private set; }
    public string? TestModeOverrideEmail { get; private set; }
    public DateTime? UpdatedUtc { get; private set; }

    public string? SystemSmtpHost { get; private set; }
    public int? SystemSmtpPort { get; private set; }
    public string? SystemSmtpUsername { get; private set; }
    public bool SystemSmtpUseStartTls { get; private set; }
    public string? SystemSmtpFromAddress { get; private set; }
    public string? SystemSmtpFromDisplayName { get; private set; }

    /// <summary>Whether a password is stored, never the password itself — a stored secret is never rendered back to the browser.</summary>
    public bool SystemSmtpPasswordIsSet { get; private set; }

    public bool IsSystemEmailConfigured { get; private set; }

    public bool SystemBannerEnabled { get; private set; }
    public string? SystemBannerMessage { get; private set; }

    public async Task OnGetAsync()
    {
        var settings = await systemSettingsService.GetAsync(CancellationToken.None);
        SystemSmtpHost = settings.SystemSmtpHost;
        SystemSmtpPort = settings.SystemSmtpPort;
        SystemSmtpUsername = settings.SystemSmtpUsername;
        SystemSmtpUseStartTls = settings.SystemSmtpUseStartTls ?? true;
        SystemSmtpFromAddress = settings.SystemSmtpFromAddress;
        SystemSmtpFromDisplayName = settings.SystemSmtpFromDisplayName;
        SystemSmtpPasswordIsSet = !string.IsNullOrWhiteSpace(settings.SystemSmtpPassword);
        IsSystemEmailConfigured = settings.IsSystemEmailConfigured;
        SystemBannerEnabled = settings.SystemBannerEnabled;
        SystemBannerMessage = settings.SystemBannerMessage;
        PiiRetentionWindowDays = settings.PiiRetentionWindowDays;
        UlsWatcherIntervalHours = settings.UlsWatcherIntervalHours;
        UlsWatcherStartHourEt = settings.UlsWatcherStartHourEt;
        SessionIngestionIntervalMinutes = settings.SessionIngestionIntervalMinutes;
        VeContactRetentionYears = settings.VeContactRetentionYears;
        AuditLogRetentionDays = settings.AuditLogRetentionDays;
        JobRunHistoryRetentionDays = settings.JobRunHistoryRetentionDays;
        VecSubmissionArchiveRetentionDays = settings.VecSubmissionArchiveRetentionDays;
        TestModeEnabled = settings.TestModeEnabled;
        TestModeOverrideEmail = settings.TestModeOverrideEmail;
        UpdatedUtc = settings.UpdatedUtc;
    }

    // Retention, schedule and test mode are saved separately because each is on its own tab: a form can
    // only speak for the fields it shows, and a retention window arriving blank means "keep forever".

    public async Task<IActionResult> OnPostRetentionAsync(
        int? piiRetentionWindowDays, int? veContactRetentionYears, int? auditLogRetentionDays,
        int? jobRunHistoryRetentionDays, int? vecSubmissionArchiveRetentionDays)
    {
        var user = await GetSystemAdminAsync();
        if (user is null) return Forbid();

        var current = await systemSettingsService.GetAsync(CancellationToken.None);
        var result = await systemSettingsService.UpdateAsync(
            piiRetentionWindowDays, veContactRetentionYears, auditLogRetentionDays, jobRunHistoryRetentionDays,
            vecSubmissionArchiveRetentionDays,
            current.UlsWatcherIntervalHours, current.UlsWatcherStartHourEt, current.SessionIngestionIntervalMinutes,
            current.TestModeEnabled, current.TestModeOverrideEmail, user.Id, CancellationToken.None);

        return Saved(result, "Retention settings updated.",
            "Could not save — each retention setting must be at least 1, or blank to keep everything.");
    }

    public async Task<IActionResult> OnPostScheduleAsync(
        int ulsWatcherIntervalHours, int ulsWatcherStartHourEt, int sessionIngestionIntervalMinutes)
    {
        var user = await GetSystemAdminAsync();
        if (user is null) return Forbid();

        var current = await systemSettingsService.GetAsync(CancellationToken.None);
        var result = await systemSettingsService.UpdateAsync(
            current.PiiRetentionWindowDays, current.VeContactRetentionYears, current.AuditLogRetentionDays,
            current.JobRunHistoryRetentionDays, current.VecSubmissionArchiveRetentionDays,
            ulsWatcherIntervalHours, ulsWatcherStartHourEt, sessionIngestionIntervalMinutes,
            current.TestModeEnabled, current.TestModeOverrideEmail, user.Id, CancellationToken.None);

        return Saved(result, "Schedule updated.",
            "Could not save — the first check must be an hour from 0 to 23, and both intervals at least 1.");
    }

    public async Task<IActionResult> OnPostTestModeAsync(bool testModeEnabled, string? testModeOverrideEmail)
    {
        var user = await GetSystemAdminAsync();
        if (user is null) return Forbid();

        var current = await systemSettingsService.GetAsync(CancellationToken.None);
        var result = await systemSettingsService.UpdateAsync(
            current.PiiRetentionWindowDays, current.VeContactRetentionYears, current.AuditLogRetentionDays,
            current.JobRunHistoryRetentionDays, current.VecSubmissionArchiveRetentionDays,
            current.UlsWatcherIntervalHours, current.UlsWatcherStartHourEt, current.SessionIngestionIntervalMinutes,
            testModeEnabled, testModeOverrideEmail, user.Id, CancellationToken.None);

        return Saved(result,
            testModeEnabled ? "Test mode is ON — no real emails will be sent." : "Test mode is off — emails go to their real recipients.",
            result == SystemSettingsActionResult.TestModeMissingOverrideEmail
                ? "Could not save — an override email address is required to turn test mode on."
                : "Could not save — a setting on the Schedule or Retention tab is out of range. Fix it there first.");
    }

    /// <summary>
    /// The signed-in user if they are a SystemAdmin right now, else null. Checked against the row, not
    /// just the [Authorize] attribute (#257): the role in the cookie dates from sign-in and is only
    /// revalidated every 30 minutes.
    /// </summary>
    private async Task<User?> GetSystemAdminAsync() =>
        await userManager.GetUserAsync(User) is { Role: UserRole.SystemAdmin } user ? user : null;

    private RedirectToPageResult Saved(SystemSettingsActionResult result, string success, string failure)
    {
        var ok = result == SystemSettingsActionResult.Success;
        TempData[ok ? "StatusMessage" : "ErrorMessage"] = ok ? success : failure;
        return RedirectToPage(new { tab = ActiveTab });
    }

    /// <summary>
    /// The deployment-wide sender used for password-reset mail. Its own form and handler, separate
    /// from the settings above — a blank password field means "keep what's stored", so this form
    /// must not be entangled with the other one's save.
    /// </summary>
    public async Task<IActionResult> OnPostSystemEmailAsync(
        string? systemSmtpHost, int? systemSmtpPort, string? systemSmtpUsername, string? systemSmtpPassword,
        bool systemSmtpUseStartTls, string? systemSmtpFromAddress, string? systemSmtpFromDisplayName)
    {
        // Role re-checked here, not just by the [Authorize(Roles = ...)] attribute (#257). The role
        // in the cookie is a claim baked in at sign-in; the row is the truth. SetRoleAsync now
        // rotates the security stamp, but revalidation is only every 30 minutes by default, and
        // during that window this handler rewrites deployment-wide SMTP credentials — the sender
        // used for password-reset mail — and the PII retention window.
        var user = await userManager.GetUserAsync(User);
        if (user is null || user.Role != UserRole.SystemAdmin)
        {
            return Forbid();
        }

        var result = await systemSettingsService.UpdateSystemEmailAsync(
            systemSmtpHost, systemSmtpPort, systemSmtpUsername,
            // Blank => null, which keeps the stored password only if the login is unchanged.
            string.IsNullOrWhiteSpace(systemSmtpPassword) ? null : systemSmtpPassword,
            systemSmtpUseStartTls, systemSmtpFromAddress, systemSmtpFromDisplayName,
            user.Id, CancellationToken.None);

        TempData[result == SystemSettingsActionResult.Success ? "StatusMessage" : "ErrorMessage"] = result switch
        {
            SystemSettingsActionResult.Success => "System email settings updated.",
            SystemSettingsActionResult.SmtpPasswordRequired =>
                "Not saved. The mail server, port or username changed, so enter the password for it too.",
            _ => "Could not save — the SMTP port must be between 1 and 65535."
        };

        return RedirectToPage(new { tab = ActiveTab });
    }

    /// <summary>Sends one message with the saved System Email settings to the signed-in admin (#633).</summary>
    public async Task<IActionResult> OnPostTestSystemEmailAsync()
    {
        // Re-checked against the row, not the cookie, like every other handler here (#257).
        var user = await userManager.GetUserAsync(User);
        if (user is null || user.Role != UserRole.SystemAdmin)
        {
            return Forbid();
        }

        EmailTestMessage.Set(TempData, await emailTestService.SendSystemTestAsync(user.Email, CancellationToken.None));
        return RedirectToPage(new { tab = ActiveTab });
    }

    /// <summary>
    /// The site-wide banner (2026-08-26) — own form/handler, same reasoning as
    /// <see cref="OnPostSystemEmailAsync"/>: unrelated to the rest of this screen.
    /// </summary>
    public async Task<IActionResult> OnPostSystemBannerAsync(bool systemBannerEnabled, string? systemBannerMessage)
    {
        var user = await userManager.GetUserAsync(User);
        if (user is null || user.Role != UserRole.SystemAdmin)
        {
            return Forbid();
        }

        var result = await systemSettingsService.UpdateSystemBannerAsync(
            systemBannerEnabled, systemBannerMessage, user.Id, CancellationToken.None);

        TempData[result == SystemSettingsActionResult.Success ? "StatusMessage" : "ErrorMessage"] = result switch
        {
            SystemSettingsActionResult.Success => systemBannerEnabled ? "Banner saved and showing." : "Banner turned off.",
            _ => "Could not save — a message is required to turn the banner on."
        };

        return RedirectToPage(new { tab = ActiveTab });
    }
}
