using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The candidate page's Reprice action (docs/vec-change.md). The seeded session's fee is $15, so a
/// payment at any other amount reads as "from before the fee changed". Square is not configured in
/// this factory, which is also why the POST test uses a payment with no link yet: nothing here may
/// reach Square, and a payment that never had a link needs none.
/// </summary>
public class CandidateRepriceTests
{
    private static async Task<int> AddPaymentAsync(
        WebAppFactory factory, decimal amount, PaymentStatus status = PaymentStatus.Unpaid, string? linkUrl = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payment = new Payment
        {
            CandidateId = factory.Seeded.CandidateId,
            Reason = PaymentReason.InitialExam,
            Amount = amount,
            Status = status,
            PaymentLinkUrl = linkUrl,
            CreatedUtc = DateTime.UtcNow
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment.Id;
    }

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

    private static string Page(WebAppFactory factory) => $"/SessionManager/CandidateDetail/{factory.Seeded.CandidateId}";

    [Fact]
    public async Task UnpaidPaymentOutOfStepWithTheSessionFee_OffersRepriceToTheCurrentFee()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, amount: 20m, linkUrl: "https://square.link/u/old");
        var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync(Page(factory));

        Assert.Contains("Reprice to $15.00", html);
        Assert.Contains("Session fee is now $15.00", html);
    }

    [Fact]
    public async Task PaymentAlreadyAtTheSessionFee_OffersNoReprice()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, amount: 15m, linkUrl: "https://square.link/u/ok");
        var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync(Page(factory));

        Assert.DoesNotContain("Reprice to", html);
    }

    [Fact]
    public async Task PaidPayment_OffersNoReprice_EvenAtADifferentAmount()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, amount: 20m, status: PaymentStatus.Paid);
        var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync(Page(factory));

        Assert.DoesNotContain("Reprice to", html);
    }

    [Fact]
    public async Task PostingReprice_ForAPaymentWithNoLink_ChangesTheAmountAndAuditsIt()
    {
        using var factory = new WebAppFactory();
        var paymentId = await AddPaymentAsync(factory, amount: 20m);
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        var response = await client.PostAsync($"{Page(factory)}?handler=RepricePayment", Form(token, paymentId));

        Assert.Equal(System.Net.HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(15m, (await db.Payments.SingleAsync(p => p.Id == paymentId)).Amount);
        Assert.Single(await db.AuditLogs.Where(a => a.Action == "PaymentRepriced").ToListAsync());
    }

    [Fact]
    public async Task PostingReprice_ForAPaymentThatBelongsToAnotherCandidate_IsForbiddenAndChangesNothing()
    {
        using var factory = new WebAppFactory();
        int otherPaymentId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var other = new Candidate
            {
                SessionId = factory.Seeded.SessionId,
                Name = "Someone Else",
                Email = "else@localhost",
                DateRegisteredUtc = DateTime.UtcNow
            };
            db.Candidates.Add(other);
            await db.SaveChangesAsync();
            var payment = new Payment
            {
                CandidateId = other.Id, Reason = PaymentReason.InitialExam, Amount = 20m,
                Status = PaymentStatus.Unpaid, CreatedUtc = DateTime.UtcNow
            };
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            otherPaymentId = payment.Id;
        }
        await AddPaymentAsync(factory, amount: 20m); // gives this candidate's page a form, so there is a token to post with
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        // The page's own candidate id is in the route; the payment id comes from the form, so the
        // handler has to re-check the two belong together (the same IDOR guard as Mark paid / Refund).
        var response = await client.PostAsync($"{Page(factory)}?handler=RepricePayment", Form(token, otherPaymentId));

        Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);

        using var verify = factory.Services.CreateScope();
        var check = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(20m, (await check.Payments.SingleAsync(p => p.Id == otherPaymentId)).Amount);
        Assert.Empty(await check.AuditLogs.Where(a => a.Action == "PaymentRepriced").ToListAsync());
    }
}
