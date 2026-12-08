using System.Globalization;
using System.Text;
using VeOps.Core.Uls;

namespace VeOps.Core.VecSubmissions;

/// <summary>A team's standing answers on the ARRL VEC session registration form (#590). All free text, so a name ARRL later accepts differently is a one-field change.</summary>
public record ArrlListingDetails(
    string? Sponsor, string? ContactName, string? ContactCallSign, string? ContactPhone, string? ContactEmail,
    string? City, string? State, string? Zip, bool WalkInsAccepted, string SessionsUrl);

/// <summary>
/// Fills in the ARRL VEC "Exam Session Registration / Request for Test Materials" text form so the
/// listing ARRL publishes reads as the team wants: sponsor, date, time, walk-in policy, contact, online
/// location and the sessions link.
///
/// <para><b>One form covers many dates.</b> The earliest session is item 1 and the rest go under item 4,
/// which ARRL says may hold "up to a years worth of exam dates". Times are local (Eastern), the zone a
/// person would write down — never UTC.</para>
///
/// <para>Item 6 uses the labels of ARRL's online form (which, unlike the text form, has a separate
/// "VE Team's website/page" box) so it can be typed across field for field.</para>
///
/// <para>Items 9–14 (materials, envelopes, supplies, proposed VE team) are not filled: a remote team
/// stocks nothing, and they are left as ARRL's blanks rather than guessed.</para>
/// </summary>
public static class ArrlSessionFormBuilder
{
    public static IReadOnlyList<string> MissingSettings(ArrlListingDetails d)
    {
        var missing = new List<string>();
        void Need(string? value, string label) { if (string.IsNullOrWhiteSpace(value)) missing.Add(label); }
        Need(d.Sponsor, "Sponsor");
        Need(d.ContactName, "Contact name");
        Need(d.ContactPhone, "Contact phone");
        Need(d.ContactEmail, "Contact email");
        Need(d.City, "City");
        Need(d.State, "State");
        Need(d.Zip, "ZIP");
        return missing;
    }

    public static string Build(ArrlListingDetails d, IEnumerable<DateTime> sessionStartsUtc)
    {
        var starts = sessionStartsUtc.OrderBy(s => s).Select(UlsSchedule.ToEastern).ToList();
        if (starts.Count == 0)
        {
            throw new ArgumentException("At least one session is needed to fill in the form.", nameof(sessionStartsUtc));
        }

        static string Date(DateTime t) => t.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        static string Time(DateTime t) => t.ToString("h:mm tt", CultureInfo.InvariantCulture);
        string yesNo(bool value) => value ? "YES" : "NO";
        var first = starts[0];
        var more = starts.Skip(1).ToList();
        var cityLine = $"{d.City}, {d.State} {d.Zip}".Trim();

        var f = new StringBuilder();
        f.AppendLine("AMERICAN RADIO RELAY LEAGUE / VEC");
        f.AppendLine("EXAM SESSION REGISTRATION/REQUEST FOR TEST MATERIALS");
        f.AppendLine("(Mail, fax 860-594-0339, or email the completed form to the ARRL VEC.)");
        f.AppendLine();
        // "1. TEST DATE: 12/15/2026" — date has no month-leading-zero ambiguity for ARRL; kept as MM/dd/yyyy.
        f.AppendLine($"1. TEST DATE: {Date(first)}    TIME (local): {Time(first)}");
        f.AppendLine();
        f.AppendLine($"2. WILL WALK-IN CANDIDATES BE ACCEPTED?   {yesNo(d.WalkInsAccepted)}");
        f.AppendLine();
        f.AppendLine($"3. WILL ADDITIONAL SITTINGS BE HELD AT THIS SESSION?   {yesNo(more.Count > 0)}");
        f.AppendLine();
        f.AppendLine("4. ADDITIONAL EXAM SESSION DATES AND TIMES.");
        foreach (var t in more)
        {
            f.AppendLine($"   {Date(t)} {Time(t)}");
        }

        f.AppendLine();
        f.AppendLine($"5. SESSION SPONSOR: {d.Sponsor}");
        f.AppendLine();
        f.AppendLine("6. LOCATION AND ADDRESS OF EXAM SITE:");
        f.AppendLine("   Exam Location: Online");
        f.AppendLine("   Exam Site Address 1: Online Exam");
        f.AppendLine($"   City: {d.City}    State: {d.State}    ZIP: {d.Zip}    Country: United States");
        f.AppendLine($"   VE Team's website/page: {d.SessionsUrl}");
        f.AppendLine();
        f.AppendLine("7. VE TEAM CONTACT PERSON:");
        f.AppendLine($"NAME: {d.ContactName}    CALL SIGN (if any): {d.ContactCallSign}");
        f.AppendLine($"PHONE: {d.ContactPhone}");
        f.AppendLine($"EMAIL ADDRESS (optional): {d.ContactEmail}");
        f.AppendLine($"ADDRESS: {cityLine}");
        f.AppendLine();
        f.AppendLine("8. VE TEAM LIAISON:     Same as Contact Person?  YES");
        f.AppendLine();
        f.AppendLine("Items 9-14 (materials, envelopes, supplies, proposed VE team): not filled in.");
        return f.ToString();
    }
}
