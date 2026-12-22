using VeOps.Core.Uls;

namespace VeOps.Core.Tests;

public class ApplicantStatusRefreshGateTests
{
    private static readonly DateTime Start = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void WhileACheckIsRunning_AnotherIsRefused_HoweverLongItTakes()
    {
        var gate = new ApplicantStatusRefreshGate();

        Assert.Null(gate.TryClaim(Start));
        Assert.NotNull(gate.TryClaim(Start));
        Assert.NotNull(gate.TryClaim(Start.AddMinutes(10)));
    }

    [Fact]
    public void AfterItFinishes_TheDebounceStillRunsFromTheStart()
    {
        var gate = new ApplicantStatusRefreshGate();
        gate.TryClaim(Start);
        gate.Release();

        Assert.Equal(50, gate.TryClaim(Start.AddSeconds(10)));
        Assert.Null(gate.TryClaim(Start.AddSeconds(60)));
    }

    [Fact]
    public void ConcurrentClaims_LetExactlyOneThrough()
    {
        var gate = new ApplicantStatusRefreshGate();
        var claimed = 0;

        Parallel.For(0, 100, _ => { if (gate.TryClaim(Start) is null) Interlocked.Increment(ref claimed); });

        Assert.Equal(1, claimed);
    }
}
