using VeOps.Core.Uls;

namespace VeOps.Core.Tests;

/// <summary>The sentence under "Check now" — and the #242 trap: a failed run is all zeros, same as a quiet one.</summary>
public class ApplicantStatusRefreshResultTests
{
    [Fact]
    public void ASuccessfulRun_ReportsTheCounts_AsGoodNews()
    {
        var (success, message) = new ApplicantStatusRefreshResult(ClassesRaised: 1, Checked: 5, Granted: 2, LookupFailures: 0, FailedSteps: 0).Describe();

        Assert.True(success);
        Assert.Contains("5 pending applicant(s) checked", message);
        Assert.Contains("2 newly granted", message);
        Assert.Contains("1 license class(es) raised", message);
    }

    [Fact]
    public void AFailedStep_IsNeverReportedAsSuccess_EvenWithZeroCounts()
    {
        var (success, message) = new ApplicantStatusRefreshResult(0, 0, 0, 0, FailedSteps: 1).Describe();

        Assert.False(success);
        Assert.Contains("did not complete", message);
    }

    [Fact]
    public void FccLookupFailures_AreSaid_NotHidden()
    {
        var (_, message) = new ApplicantStatusRefreshResult(0, 3, 0, LookupFailures: 2, FailedSteps: 0).Describe();

        Assert.Contains("2 FCC lookup(s) failed", message);
    }
}
