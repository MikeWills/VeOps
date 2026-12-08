namespace VeOps.Core.Entities;

/// <summary>
/// Which exam levels a candidate is booking (#580). A <b>flags</b> enum because a candidate may sit
/// one to three levels in a single block and the booking is one row; the same values key
/// <see cref="TeamBookingDuration"/> with exactly one flag set.
///
/// <para>Deliberately not <see cref="LicenseClass"/>: that is a candidate's <i>result</i>, with a
/// <c>None</c> meaning "no prior license", and it cannot be combined. This is a <i>request</i>.</para>
/// </summary>
[Flags]
public enum ExamLevels
{
    None = 0,
    Technician = 1,
    General = 2,
    Extra = 4
}
