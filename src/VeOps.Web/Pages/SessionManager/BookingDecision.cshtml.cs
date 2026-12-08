using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Web.Pages.SessionManager;

/// <summary>
/// Approve or decline a booking request (#580). POST-only: the list that offers the buttons lives on
/// the Sessions page, so a GET here just goes back to it. Access and every rule about whether the
/// time can still be given are in <see cref="BookingDecisionService"/>, not here.
/// </summary>
[Authorize(Roles = RoleGroups.AllRoles)]
public class BookingDecisionModel(
    AppDbContext dbContext, UserManager<User> userManager, BookingDecisionService decisions) : PageModel
{
    public IActionResult OnGet() => RedirectToPage("/SessionManager/Index");

    public async Task<IActionResult> OnPostApproveAsync(int requestId, int slotId)
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        var result = await decisions.ApproveAsync(user, requestId, slotId, HttpContext.RequestAborted);

        Report(result.Outcome);
        return RedirectToPage("/SessionManager/Index");
    }

    public async Task<IActionResult> OnPostDeclineAsync(int requestId)
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        var result = await decisions.DeclineAsync(user, requestId, HttpContext.RequestAborted);

        Report(result.Outcome);
        return RedirectToPage("/SessionManager/Index");
    }

    public async Task<IActionResult> OnPostCancelAsync(int requestId)
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        var result = await decisions.CancelAsync(user, requestId, HttpContext.RequestAborted);

        Report(result.Outcome);
        return RedirectToPage("/SessionManager/Index");
    }

    private void Report(BookingDecisionOutcome outcome)
    {
        if (outcome == BookingDecisionOutcome.Approved)
        {
            TempData["StatusMessage"] = "Approved. The candidate's other times were closed.";
        }
        else if (outcome == BookingDecisionOutcome.Declined)
        {
            TempData["StatusMessage"] = "Request declined.";
        }
        else if (outcome == BookingDecisionOutcome.Cancelled)
        {
            // The candidate is not emailed, so say what is left for the person cancelling to do.
            TempData["StatusMessage"] = "Booking cancelled and the time is open again. Tell the candidate yourself; they are not emailed. "
                + "The ExamTools session is removed on the next refresh unless a candidate has registered for it.";
        }
        else
        {
            TempData["ErrorMessage"] = outcome switch
            {
                BookingDecisionOutcome.SlotUnavailable =>
                    "That time can no longer be given: its availability changed, someone else holds it, or it is too close to now.",
                BookingDecisionOutcome.NotPending => "That request was already decided.",
                BookingDecisionOutcome.NotApproved => "Only an approved booking can be cancelled; that one is not approved (or was already cancelled).",
                BookingDecisionOutcome.Forbidden => "You cannot decide requests for that team.",
                _ => "That request could not be found."
            };
        }
    }
}
