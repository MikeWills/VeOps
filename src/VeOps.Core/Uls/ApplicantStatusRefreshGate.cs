namespace VeOps.Core.Uls;

/// <summary>
/// Lets one "Check now" run at a time, and at most one start per <see cref="Debounce"/>. Register as a
/// singleton. Claimed atomically before any work: reading the last JobRunHistory row instead left a
/// window, because the FCC step's row is not written until every team's results have been re-read.
/// In memory because Web is a single process; a restart clearing it costs one early check at most.
/// </summary>
public class ApplicantStatusRefreshGate
{
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(60);

    private readonly Lock sync = new();
    private bool running;
    private DateTime? lastStartedUtc;

    /// <summary>
    /// Null when claimed, and the caller must then <see cref="Release"/>. Otherwise the seconds left
    /// to wait, where 0 means a check is still running and there is no known end.
    /// </summary>
    public int? TryClaim(DateTime utcNow)
    {
        lock (sync)
        {
            if (running)
            {
                return 0;
            }

            if (lastStartedUtc is { } started && utcNow - started < Debounce)
            {
                return (int)Math.Ceiling((Debounce - (utcNow - started)).TotalSeconds);
            }

            running = true;
            lastStartedUtc = utcNow;
            return null;
        }
    }

    public void Release()
    {
        lock (sync)
        {
            running = false;
        }
    }
}
