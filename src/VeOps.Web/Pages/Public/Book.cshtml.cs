using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Web.Pages.Public;

/// <summary>
/// Where a candidate asks for an exam time (#580). <b>Anonymous, and it has to be</b> — the person
/// asking has no account and may never become a candidate. See <c>docs/booking.md</c>.
///
/// <para>Shaped like the other public pages: a GET that only reads, a POST that writes, antiforgery on
/// the form, and the <c>/Book</c> prefix in the Interactive rate-limit bucket. <b>Every time the
/// browser posts is recomputed server-side</b> by <see cref="BookingRequestService"/> — the checkbox
/// values are a convenience, never an authority.</para>
///
/// <para>Identified by the team's ExamTools code in the URL (<c>/Book/HRCC</c>), which is already
/// public. A team takes bookings when it has upcoming availability, so there is no separate switch.</para>
/// </summary>
[AllowAnonymous]
public class BookModel(AppDbContext dbContext, BookingSlotService slotService, BookingRequestService requestService)
    : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string TeamCode { get; set; } = string.Empty;

    /// <summary>Which exam levels, as repeated <c>level=</c> values — a flags enum does not bind from repeated checkboxes.</summary>
    [BindProperty(SupportsGet = true, Name = "level")]
    public List<ExamLevels> LevelChoices { get; set; } = [];

    [BindProperty(Name = "slot")]
    public List<string> SlotChoices { get; set; } = [];

    [BindProperty]
    public string? Name { get; set; }

    [BindProperty]
    public string? Email { get; set; }

    [BindProperty]
    public string? CallSignInput { get; set; }

    [BindProperty(SupportsGet = true)]
    public bool Done { get; set; }

    public string TeamName { get; private set; } = string.Empty;
    public ExamLevels Levels => LevelChoices.Aggregate(ExamLevels.None, (all, one) => all | one);
    public IReadOnlyList<(DateOnly Date, IReadOnlyList<(string Value, string Label)> Times)> Days { get; private set; } = [];
    public string ZoneLabel { get; private set; } = string.Empty;
    public string? ErrorMessage { get; private set; }
    public int MaxSlots => BookingRequestService.MaxSlots;

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoadTeamAsync())
        {
            return NotFound();
        }

        await LoadSlotsAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadTeamAsync())
        {
            return NotFound();
        }

        var starts = new List<DateTime>();
        var locations = new Dictionary<DateTime, int?>();
        foreach (var raw in SlotChoices)
        {
            if (BookingSlotValue.TryParse(raw, out var parsed, out var locationId))
            {
                starts.Add(parsed);
                locations[parsed] = locationId;
            }
        }

        var result = await requestService.SubmitAsync(
            new BookingSubmission(teamId, Name ?? string.Empty, Email ?? string.Empty, CallSignInput, Levels, starts, locations),
            HttpContext.RequestAborted);

        if (result.Outcome == BookingSubmitOutcome.Submitted)
        {
            return RedirectToPage(new { teamCode = TeamCode, done = true });
        }

        ErrorMessage = result.Outcome switch
        {
            BookingSubmitOutcome.InvalidName => "Please enter your name.",
            BookingSubmitOutcome.InvalidEmail => "Please enter a valid email address.",
            BookingSubmitOutcome.InvalidCallSign => "That does not look like a call sign. Leave it blank if you do not have one.",
            BookingSubmitOutcome.NoLevels => "Choose at least one exam level.",
            BookingSubmitOutcome.BadSlotCount => $"Pick between 1 and {MaxSlots} times.",
            BookingSubmitOutcome.SlotUnavailable => "One of those times is no longer available. Here is the current list.",
            BookingSubmitOutcome.TooManyPending => "You already have several requests waiting. Please wait to hear back before sending another.",
            _ => "That could not be sent. Please try again."
        };

        await LoadSlotsAsync();
        return Page();
    }

    private int teamId;

    private async Task<bool> LoadTeamAsync()
    {
        var code = (TeamCode ?? string.Empty).Trim().ToUpper();
        if (code.Length == 0)
        {
            return false;
        }

        // Projected: Team's credential columns are encrypted, and decrypting every secret to read a
        // name would be a lot to do for an anonymous request.
        var team = await dbContext.Teams.AsNoTracking()
            .Where(t => t.ExamToolsTeamCode != null && t.ExamToolsTeamCode.ToUpper() == code)
            .Select(t => new { t.Id, t.Name })
            .FirstOrDefaultAsync(HttpContext.RequestAborted);
        if (team is null)
        {
            return false;
        }

        teamId = team.Id;
        TeamName = team.Name;
        return true;
    }

    private async Task LoadSlotsAsync()
    {
        var zone = await slotService.GetZoneAsync(teamId, HttpContext.RequestAborted);
        ZoneLabel = zone.Id == "America/New_York" ? "Eastern time" : zone.Id;

        if (Levels == ExamLevels.None)
        {
            return;
        }

        var slots = await slotService.GetSlotsAsync(teamId, Levels, HttpContext.RequestAborted);

        // Names for the saved places, so each time says plainly whether it is online or in person.
        var places = await dbContext.TeamLocations.AsNoTracking()
            .Where(l => l.TeamId == teamId)
            .ToDictionaryAsync(l => l.Id, HttpContext.RequestAborted);
        string Place(int? id) => id is { } known && places.TryGetValue(known, out var place)
            ? "In person: " + place.Name + (string.IsNullOrWhiteSpace(place.City) ? "" : ", " + place.City)
            : "Online";

        Days = [.. slots
            .Select(s => (Local: TimeZoneInfo.ConvertTimeFromUtc(s.StartUtc, zone), Slot: s))
            .GroupBy(s => DateOnly.FromDateTime(s.Local))
            .OrderBy(g => g.Key)
            .Select(g => (g.Key, (IReadOnlyList<(string, string)>)[.. g
                .OrderBy(s => s.Slot.StartUtc).ThenBy(s => s.Slot.LocationId ?? 0)
                .Select(s => (BookingSlotValue.Format(s.Slot.StartUtc, s.Slot.LocationId),
                    s.Local.ToString("h:mm tt", CultureInfo.InvariantCulture) + " · " + Place(s.Slot.LocationId)))]))];
    }
}
