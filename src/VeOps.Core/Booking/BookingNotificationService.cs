using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.Email;
using VeOps.Core.Entities;
using VeOps.Core.Integrations;
using VeOps.Core.Notifications;

namespace VeOps.Core.Booking;

public record BookingNotificationResult(int Sent, int Failed);

/// <summary>
/// The four booking emails (#580): "we got your request", the notice to the people who can act on it,
/// approved, and declined. Scan-based and idempotent like every notifier here — a marker column per
/// email is both the filter and the guard, saved straight after its own send, and a failed send leaves
/// its marker null so the next tick retries.
///
/// <list type="bullet">
/// <item><b>A candidate approved is never also told "declined".</b> Approval closes the other times
/// silently, so there is nothing to send for them. Decline is the only "no", and it is whole-request.</item>
/// <item><b>A request decided before its receipt went out gets the decision only.</b> A receipt after
/// the fact is noise; the marker is stamped without sending so the request is not reconsidered.</item>
/// <item><b>Expired sends nothing.</b> The candidate's times had all passed; there is no useful thing
/// to tell them and no decision anyone made.</item>
/// <item><b>Optional-integration pattern:</b> unconfigured or muted email skips quietly and stamps
/// nothing. <b>But nothing is backfilled</b> — only requests from the last <see cref="Window"/> are
/// considered, so configuring email later never mails people about last month.</item>
/// </list>
///
/// <para><b>Text is fixed here, not team-editable.</b> These do not go through the message-rule engine:
/// its subjects are candidates and payments, and its recipients are fixed roles, whereas the staff
/// notice goes to whichever leads cover the time. Making them editable means a new trigger subject
/// type and is recorded in <c>docs/booking.md</c> as the next step if a team asks.</para>
/// </summary>
public class BookingNotificationService(
    AppDbContext dbContext,
    IEmailSender emailSender,
    TeamIntegrationState integrationState,
    TimeProvider timeProvider,
    IOptions<AppOptions> appOptions,
    ILogger<BookingNotificationService> logger)
{
    /// <summary>How far back a request is still worth emailing about.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public async Task<BookingNotificationResult> RunAsync(Team team, CancellationToken cancellationToken)
    {
        if (!team.IsEmailConfigured)
        {
            logger.LogInformation("Booking emails skipped for team {TeamId}: email is not configured", team.Id);
            return new BookingNotificationResult(0, 0);
        }

        if (!integrationState.ShouldCall(team, TeamIntegration.Email, "sending booking emails"))
        {
            return new BookingNotificationResult(0, 0);
        }

        var emailSettings = await dbContext.EmailSettings.AsNoTracking()
            .FirstOrDefaultAsync(e => e.TeamId == team.Id, cancellationToken);
        if (emailSettings is null)
        {
            logger.LogInformation("Booking emails skipped for team {TeamId}: no email settings row", team.Id);
            return new BookingNotificationResult(0, 0);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var floor = now - Window;
        var credentials = team.ToEmailCredentials();
        var sent = 0;
        var failed = 0;

        // Receipts and staff notices: requests still waiting. Requests already decided with no receipt
        // are stamped, not mailed — see the class remarks.
        var open = await dbContext.BookingRequests.Include(r => r.Slots)
            .Where(r => r.TeamId == team.Id && r.CreatedUtc >= floor
                && (r.ReceiptSentUtc == null || r.StaffNoticeSentUtc == null))
            .ToListAsync(cancellationToken);

        foreach (var request in open)
        {
            if (request.Status != BookingStatus.Pending)
            {
                request.ReceiptSentUtc ??= now;
                request.StaffNoticeSentUtc ??= now;
                await dbContext.SaveChangesAsync(cancellationToken);
                continue;
            }

            if (request.ReceiptSentUtc is null)
            {
                var receiptSent = await TrySendAsync(request,
                    () => emailSender.SendAsync(credentials, Receipt(request, emailSettings), cancellationToken),
                    () => request.ReceiptSentUtc = now, cancellationToken);
                if (receiptSent) sent++; else failed++;
            }

            if (request.StaffNoticeSentUtc is null)
            {
                var recipients = await StaffRecipientsAsync(team, request, cancellationToken);
                if (recipients.Count == 0)
                {
                    logger.LogWarning("Booking request {RequestId} has no one to notify on team {TeamId}", request.Id, team.Id);
                    continue;
                }

                var allSent = true;
                foreach (var to in recipients)
                {
                    try
                    {
                        await emailSender.SendAsync(credentials, StaffNotice(request, to, emailSettings), cancellationToken);
                        sent++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        allSent = false;
                        failed++;
                        logger.LogError(ex, "Booking notice for request {RequestId} failed", request.Id);
                    }
                }

                // Marked only when every recipient got it. A retry re-sends to the ones who already
                // had it, which is the cheaper mistake than a lead who never heard.
                if (allSent)
                {
                    request.StaffNoticeSentUtc = now;
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
            }
        }

        var decided = await dbContext.BookingRequests.Include(r => r.Slots)
            .Where(r => r.TeamId == team.Id && r.DecisionEmailSentUtc == null && r.DecidedUtc >= floor
                && (r.Status == BookingStatus.Approved || r.Status == BookingStatus.Declined))
            .ToListAsync(cancellationToken);

        foreach (var request in decided)
        {
            var ok = await TrySendAsync(request,
                () => emailSender.SendAsync(credentials, Decision(request, emailSettings), cancellationToken),
                () => request.DecisionEmailSentUtc = now, cancellationToken);
            if (ok) sent++; else failed++;
        }

        if (sent + failed > 0)
        {
            logger.LogInformation("Booking emails for team {TeamId}: sent {Sent}, failed {Failed}", team.Id, sent, failed);
        }

        return new BookingNotificationResult(sent, failed);
    }

    private async Task<bool> TrySendAsync(BookingRequest request, Func<Task> send, Action stamp, CancellationToken cancellationToken)
    {
        try
        {
            await send();
            stamp();
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The address is not logged: it is PII, and the request id finds the row.
            logger.LogError(ex, "Booking email for request {RequestId} failed", request.Id);
            return false;
        }
    }

    /// <summary>
    /// The leads whose window covers any offered time, plus the Session Manager each operates under,
    /// one entry per distinct address. When no window covers any of them (a window was removed after
    /// the request was made) the team's managers hear instead, so a request never reaches nobody.
    /// </summary>
    private async Task<IReadOnlyList<string>> StaffRecipientsAsync(Team team, BookingRequest request, CancellationToken cancellationToken)
    {
        var settings = await dbContext.TeamBookingSettings.AsNoTracking()
            .SingleOrDefaultAsync(s => s.TeamId == team.Id, cancellationToken);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(settings?.TimeZoneId ?? "America/New_York");

        var dates = request.Slots
            .Select(s => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc), zone)))
            .Distinct().ToList();
        var windows = await dbContext.AvailabilityWindows.AsNoTracking()
            .Where(w => w.TeamId == team.Id && dates.Contains(w.Date))
            .ToListAsync(cancellationToken);

        var leadIds = windows
            .Where(w => request.Slots.Any(s => Covers(w, s, zone)))
            .Select(w => w.LeadUserId).Distinct().ToList();

        // Only people who work this team today and can sign in: a lead who has since left it still
        // has windows, and a lead's Session Manager may span several teams or none of this one.
        // "Deactivated" is LockoutEnd == MaxValue; there is no IsActive flag (see User.IsDeactivated).
        IQueryable<User> Active(IQueryable<User> q) => q.Where(u =>
            u.UserTeams.Any(ut => ut.TeamId == team.Id) && (u.LockoutEnd == null || u.LockoutEnd != DateTimeOffset.MaxValue));

        var users = new List<(string? Email, string? ManagerEmail)>();
        if (leadIds.Count > 0)
        {
            users.AddRange((await Active(dbContext.Users.AsNoTracking().Where(u => leadIds.Contains(u.Id)))
                .Select(u => new
                {
                    u.Email,
                    ManagerEmail = u.ManagedByUser != null
                        && u.ManagedByUser.UserTeams.Any(ut => ut.TeamId == team.Id)
                        && (u.ManagedByUser.LockoutEnd == null || u.ManagedByUser.LockoutEnd != DateTimeOffset.MaxValue)
                        ? u.ManagedByUser.Email : null
                })
                .ToListAsync(cancellationToken)).Select(u => (u.Email, u.ManagerEmail)));
        }

        // Nobody valid covers it — a window was removed, or every covering lead has left or is locked
        // out — so the team's managers hear instead, and a request never reaches nobody.
        if (users.Count == 0)
        {
            users.AddRange((await Active(dbContext.Users.AsNoTracking()
                    .Where(u => u.Role == UserRole.TeamAdmin || u.Role == UserRole.SessionManager))
                .Select(u => u.Email)
                .ToListAsync(cancellationToken)).Select(e => (e, (string?)null)));
        }

        return [.. users
            .SelectMany(u => new[] { u.Email, u.ManagerEmail })
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool Covers(AvailabilityWindow window, BookingRequestSlot slot, TimeZoneInfo zone)
    {
        var start = window.Date.ToDateTime(window.StartTime, DateTimeKind.Unspecified);
        var end = window.Date.ToDateTime(window.EndTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(start) || zone.IsInvalidTime(end))
        {
            return false;
        }

        var startUtc = TimeZoneInfo.ConvertTimeToUtc(start, zone);
        var endUtc = TimeZoneInfo.ConvertTimeToUtc(end, zone);
        var slotStart = DateTime.SpecifyKind(slot.StartUtc, DateTimeKind.Utc);
        var slotEnd = DateTime.SpecifyKind(slot.EndUtc, DateTimeKind.Utc);
        return startUtc <= slotStart && slotEnd <= endUtc;
    }

    private static string H(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string TimesList(IEnumerable<BookingRequestSlot> slots) =>
        "<ul>" + string.Join("", slots.OrderBy(s => s.StartUtc)
            .Select(s => $"<li>{H(SessionTimeFormatter.ForCandidate(DateTime.SpecifyKind(s.StartUtc, DateTimeKind.Utc)))}</li>")) + "</ul>";

    // The candidate-facing mail below deliberately contains nothing the submitter typed except the
    // times, which are validated slots. Anyone can submit the public form with any address, so a free
    // text name would let the app relay a stranger's words to a stranger's inbox.
    private static EmailMessage ToCandidate(BookingRequest request, EmailSettings settings, string subject, string body) =>
        new(request.Email, settings.FromAddress, settings.FromDisplayName, settings.ReplyToAddress, subject, body,
            BccAddress: settings.BccAddress);

    private EmailMessage Receipt(BookingRequest request, EmailSettings settings) =>
        ToCandidate(request, settings, "We got your request",
            "<p>Hello,</p>" +
            "<p>We got your request for an exam time. A volunteer will review it and email you again.</p>" +
            $"<p>The times you offered:</p>{TimesList(request.Slots)}" +
            "<p>You only need to wait for one reply about the time that works. You do not need to send anything else.</p>");

    private static EmailMessage Decision(BookingRequest request, EmailSettings settings)
    {
        if (request.Status == BookingStatus.Approved)
        {
            var approved = request.Slots.Where(s => s.Status == BookingSlotStatus.Approved);
            return ToCandidate(request, settings, "Your exam time is approved",
                "<p>Hello,</p>" +
                $"<p>Good news — your exam time is approved:</p>{TimesList(approved)}" +
                "<p>You will receive the session details and payment information separately. " +
                "If this time no longer works, reply to this email as soon as you can.</p>");
        }

        return ToCandidate(request, settings, "We are unable to schedule your exam request",
            "<p>Hello,</p>" +
            "<p>We are unable to schedule the times you requested. You are welcome to look at the booking page " +
            "again for other times.</p>");
    }

    private EmailMessage StaffNotice(BookingRequest request, string to, EmailSettings settings) =>
        new(to, settings.FromAddress, settings.FromDisplayName, settings.ReplyToAddress,
            "New exam booking request",
            $"<p>A candidate asked for an exam time.</p><ul><li>Name: {H(request.CandidateName)}</li>" +
            $"<li>Exams: {H(request.Levels.ToString())}</li></ul>" +
            $"<p>Times offered:</p>{TimesList(request.Slots)}" +
            $"<p><a href=\"{H(appOptions.Value.PublicBaseUrl.TrimEnd('/'))}/SessionManager#booking-requests\">" +
            $"{H(appOptions.Value.PublicBaseUrl.TrimEnd('/'))}/SessionManager</a> — approve one time or decline.</p>");
}
