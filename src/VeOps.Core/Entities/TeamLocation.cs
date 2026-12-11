namespace VeOps.Core.Entities;

/// <summary>
/// A physical place a team has chosen from its saved locations in ExamTools, so a booked session can
/// be in person (#575). <b>A snapshot, not a link</b>: the fields are copied when the team picks the
/// location, because a created session carries them itself (<c>address</c>, <c>geoPoint</c>, city,
/// state, ZIP) alongside the location id. Only physical ("full") locations are saved here; an online
/// booking needs none.
///
/// <para>Field mapping verified read-only against live data on 2026-12-08: a location's <c>addr</c>
/// is the session's <c>address</c>, its <c>location</c> (GeoJSON point) is the session's
/// <c>geoPoint</c>, and city/state/zip are copied unchanged.</para>
/// </summary>
public class TeamLocation
{
    public int Id { get; set; }

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>The location's id in ExamTools (<c>_id</c>); what a session's <c>teamLoc</c> names. Unique per team.</summary>
    public string ExamToolsLocationId { get; set; } = string.Empty;

    /// <summary>ExamTools' <c>addrName</c>: the name a person picks it by.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Street address (<c>addr</c>).</summary>
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }

    /// <summary>The location's GeoJSON point (<c>location</c>), as ExamTools returned it. Null when it had none.</summary>
    public string? GeoPointJson { get; set; }

    /// <summary>One line for people: "Name — street, City, ST".</summary>
    public string Describe()
    {
        var place = string.Join(", ", new[] { Address, City, State }.Where(p => !string.IsNullOrWhiteSpace(p)));
        return string.IsNullOrWhiteSpace(place) ? Name : $"{Name} — {place}";
    }
}
