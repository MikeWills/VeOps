using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace VeOps.Web.Pages;

// Public by design, like Privacy: Discord links to it from the bot's profile.
[AllowAnonymous]
public class TermsModel : PageModel
{
}
