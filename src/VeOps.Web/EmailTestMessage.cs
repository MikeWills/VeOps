using Microsoft.AspNetCore.Mvc.ViewFeatures;
using VeOps.Core.Email;

namespace VeOps.Web;

/// <summary>What both "Send test email" buttons say afterwards (#633) — one wording for two screens.</summary>
public static class EmailTestMessage
{
    public static void Set(ITempDataDictionary tempData, EmailTestResult result)
    {
        var sent = result.Outcome is EmailTestOutcome.Sent or EmailTestOutcome.SentToOverride;
        tempData[sent ? "StatusMessage" : "ErrorMessage"] = result.Outcome switch
        {
            EmailTestOutcome.Sent => $"Test email sent to {result.Detail}. If it doesn't arrive, check the spam folder.",
            EmailTestOutcome.SentToOverride => $"Test email sent to {result.Detail}, because test mode is on.",
            EmailTestOutcome.NotConfigured => "Save the email settings first, then send a test.",
            EmailTestOutcome.NoRecipient => "Your account has no email address to send a test to.",
            _ => $"The test email could not be sent. {result.Detail}"
        };
    }
}
