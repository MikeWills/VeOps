using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The candidate page's Regenerate link action: an unpaid payment with no link, which is what the
/// stale-link cleanup leaves behind. The seeded session's fee is $15, so a $15 payment is in step
/// with it and Reprice is not on offer. Square is not configured in this factory, so nothing here may
/// reach Square.
/// </summary>
public class CandidateRegenerateLinkTests
{
    private static async Task<int> AddPaymentAsync(
        WebAppFactory factory, PaymentStatus status = PaymentStatus.Unpaid, string? linkUrl = null, DateTime? purgedUtc = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payment = new Payment
        {
            CandidateId = factory.Seeded.CandidateId,
            Reason = PaymentReason.InitialExam,
            Amount = 15m,
            Status = status,
            PaymentLinkUrl = linkUrl,
            SquareLinkPurgedUtc = purgedUtc,
            CreatedUtc = DateTime.UtcNow.AddDays(-90)
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment.Id;
    }

    private static string Page(WebAppFactory factory) => $"/SessionManager/CandidateDetail/{factory.Seeded.CandidateId}";

    private static async Task<string> TokenAsync(HttpClient client, string url)
    {
        var page = await client.GetStringAsync(url);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return token;
    }

    private static FormUrlEncodedContent Form(string token, int paymentId) => new(
    [
        new KeyValuePair<string, string>("__RequestVerificationToken", token),
        new KeyValuePair<string, string>("paymentId", paymentId.ToString())
    ]);

    [Fact]
    public async Task UnpaidPaymentWithNoLink_OffersRegenerateLink()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, purgedUtc: DateTime.UtcNow.AddDays(-5));
        var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync(Page(factory));

        Assert.Contains("Regenerate link", html);
    }

    [Fact]
    public async Task PaymentThatStillHasALink_OffersNoRegenerateLink()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, linkUrl: "https://square.link/u/live");
        var client = factory.CreateClientAs(UserRole.SessionManager);

        Assert.DoesNotContain("Regenerate link", await client.GetStringAsync(Page(factory)));
    }

    [Fact]
    public async Task PaidPayment_OffersNoRegenerateLink()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, PaymentStatus.Paid);
        var client = factory.CreateClientAs(UserRole.SessionManager);

        Assert.DoesNotContain("Regenerate link", await client.GetStringAsync(Page(factory)));
    }

    [Fact]
    public async Task PostingRegenerateLink_WithSquareNotConfigured_ChangesNothing()
    {
        using var factory = new WebAppFactory();
        var paymentId = await AddPaymentAsync(factory, purgedUtc: DateTime.UtcNow.AddDays(-5));
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        var response = await client.PostAsync($"{Page(factory)}?handler=RegenerateLink", Form(token, paymentId));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Payments.SingleAsync(p => p.Id == paymentId);
        Assert.NotNull(saved.SquareLinkPurgedUtc);
        Assert.Null(saved.PaymentLinkUrl);
        Assert.Empty(await db.AuditLogs.Where(a => a.Action == "PaymentLinkRegenerated").ToListAsync());
    }

    [Fact]
    public async Task PostingRegenerateLink_ForAnotherCandidatesPayment_IsForbidden()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory); // gives this candidate's page a form, so there is a token to post with
        int otherPaymentId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var other = new Candidate
            {
                SessionId = factory.Seeded.SessionId, Name = "Someone Else", Email = "else@localhost",
                DateRegisteredUtc = DateTime.UtcNow
            };
            db.Candidates.Add(other);
            await db.SaveChangesAsync();
            var payment = new Payment
            {
                CandidateId = other.Id, Reason = PaymentReason.InitialExam, Amount = 15m,
                Status = PaymentStatus.Unpaid, SquareLinkPurgedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow.AddDays(-90)
            };
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            otherPaymentId = payment.Id;
        }
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        var response = await client.PostAsync($"{Page(factory)}?handler=RegenerateLink", Form(token, otherPaymentId));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
