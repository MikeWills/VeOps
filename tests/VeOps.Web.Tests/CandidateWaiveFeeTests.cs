using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The candidate page's Waive fee action — a Session Manager marking an unpaid payment as owing
/// nothing (a veteran, or anyone else the team does not charge). Square is not configured in this
/// factory, so the POST test uses a payment with no link yet: nothing here may reach Square.
/// </summary>
public class CandidateWaiveFeeTests
{
    private static async Task<int> AddPaymentAsync(WebAppFactory factory, PaymentStatus status = PaymentStatus.Unpaid)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payment = new Payment
        {
            CandidateId = factory.Seeded.CandidateId,
            Reason = PaymentReason.InitialExam,
            Amount = 15m,
            Status = status,
            CreatedUtc = DateTime.UtcNow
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

    private static FormUrlEncodedContent Form(string token, int paymentId, string? reason) => new(
    [
        new KeyValuePair<string, string>("__RequestVerificationToken", token),
        new KeyValuePair<string, string>("paymentId", paymentId.ToString()),
        new KeyValuePair<string, string>("reason", reason ?? "")
    ]);

    [Fact]
    public async Task UnpaidPayment_OffersWaiveFee_AndAModalThatAsksWhy()
    {
        using var factory = new WebAppFactory();
        var paymentId = await AddPaymentAsync(factory);
        var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync(Page(factory));

        Assert.Contains("Waive fee", html);
        Assert.Contains($"waiveFeeModal-{paymentId}", html);
    }

    [Fact]
    public async Task PaidPayment_OffersNoWaiveFee()
    {
        using var factory = new WebAppFactory();
        await AddPaymentAsync(factory, PaymentStatus.Paid);
        var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync(Page(factory));

        Assert.DoesNotContain("waiveFeeModal-", html);
    }

    [Fact]
    public async Task PostingWaiveFee_MarksThePaymentNotApplicableAndAuditsTheReason()
    {
        using var factory = new WebAppFactory();
        var paymentId = await AddPaymentAsync(factory);
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        var response = await client.PostAsync($"{Page(factory)}?handler=WaiveFee", Form(token, paymentId, "Veteran"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.Payments.SingleAsync(p => p.Id == paymentId);
        Assert.Equal(PaymentStatus.NotApplicable, saved.Status);
        Assert.Equal(0m, saved.Amount);
        var audit = Assert.Single(await db.AuditLogs.Where(a => a.Action == "PaymentWaived").ToListAsync());
        Assert.Contains("Veteran", audit.Details);
        Assert.NotNull(audit.UserId);
    }

    [Fact]
    public async Task PostingWaiveFee_WithNoReason_ChangesNothing()
    {
        using var factory = new WebAppFactory();
        var paymentId = await AddPaymentAsync(factory);
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        await client.PostAsync($"{Page(factory)}?handler=WaiveFee", Form(token, paymentId, "   "));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // A waiver without a recorded reason is just a payment that quietly stopped being owed.
        Assert.Equal(PaymentStatus.Unpaid, (await db.Payments.SingleAsync(p => p.Id == paymentId)).Status);
        Assert.Empty(await db.AuditLogs.Where(a => a.Action == "PaymentWaived").ToListAsync());
    }

    [Fact]
    public async Task PostingWaiveFee_ForAnotherCandidatesPayment_IsForbiddenAndChangesNothing()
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
                Status = PaymentStatus.Unpaid, CreatedUtc = DateTime.UtcNow
            };
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            otherPaymentId = payment.Id;
        }
        var client = factory.CreateClientAs(UserRole.SessionManager);
        var token = await TokenAsync(client, Page(factory));

        var response = await client.PostAsync($"{Page(factory)}?handler=WaiveFee", Form(token, otherPaymentId, "Veteran"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var verify = factory.Services.CreateScope();
        var check = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(PaymentStatus.Unpaid, (await check.Payments.SingleAsync(p => p.Id == otherPaymentId)).Status);
    }
}
