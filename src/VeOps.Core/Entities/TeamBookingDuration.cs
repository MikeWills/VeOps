namespace VeOps.Core.Entities;

/// <summary>
/// How long one exam level takes for one team (#580). A candidate's booking length is the <b>sum</b>
/// of the levels they pick. A level with no row uses <c>BookingDefaults</c> (30 / 30 / 45), so a team
/// only stores the lengths it changed.
/// </summary>
public class TeamBookingDuration
{
    public int Id { get; set; }

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>Exactly one flag set; unique per team.</summary>
    public ExamLevels Level { get; set; }

    public int Minutes { get; set; }
}
