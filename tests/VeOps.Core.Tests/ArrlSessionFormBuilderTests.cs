using VeOps.Core.VecSubmissions;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>The ARRL VEC "Exam Session Registration" form, filled in from team settings and sessions (#590).</summary>
public class ArrlSessionFormBuilderTests
{
    private static readonly ArrlListingDetails Team = new(
        Sponsor: "Mankato Area Radio Club", ContactName: "Mike Wills", ContactCallSign: "WX0MIK",
        ContactPhone: "(507) 381-4969", ContactEmail: "wx0mik@gmail.com",
        City: "Mankato", State: "MN", Zip: "56001-9999", WalkInsAccepted: false,
        SessionsUrl: "https://hamstudy.org/sessions/MARC/all?includeFull=1");

    // 01:30 UTC Dec 16 = 8:30 PM ET Dec 15 (the screenshot's session).
    private static readonly DateTime Dec15Evening = new(2026, 12, 16, 1, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void FirstSession_FillsTestDateAndLocalTime_InEastern()
    {
        var text = ArrlSessionFormBuilder.Build(Team, [Dec15Evening]);

        Assert.Contains("1. TEST DATE: 12/15/2026", text);
        Assert.Contains("TIME (local): 8:30 PM", text);
    }

    [Fact]
    public void WalkIns_AreAnsweredFromTheTeamSetting()
    {
        Assert.Contains("2. WILL WALK-IN CANDIDATES BE ACCEPTED?   NO", ArrlSessionFormBuilder.Build(Team, [Dec15Evening]));
        Assert.Contains("2. WILL WALK-IN CANDIDATES BE ACCEPTED?   YES", ArrlSessionFormBuilder.Build(Team with { WalkInsAccepted = true }, [Dec15Evening]));
    }

    [Fact]
    public void OneSession_SaysNoAdditionalSittings()
    {
        var text = ArrlSessionFormBuilder.Build(Team, [Dec15Evening]);

        Assert.Contains("3. WILL ADDITIONAL SITTINGS BE HELD AT THIS SESSION?   NO", text);
    }

    [Fact]
    public void SeveralSessions_ListTheRestUnderItem4_InDateOrder()
    {
        var later = new DateTime(2027, 1, 20, 1, 30, 0, DateTimeKind.Utc);   // 8:30 PM ET Jan 19
        var middle = new DateTime(2027, 1, 6, 1, 30, 0, DateTimeKind.Utc);   // 8:30 PM ET Jan 5

        var text = ArrlSessionFormBuilder.Build(Team, [later, Dec15Evening, middle]);

        Assert.Contains("1. TEST DATE: 12/15/2026", text);
        Assert.Contains("3. WILL ADDITIONAL SITTINGS BE HELD AT THIS SESSION?   YES", text);
        var jan5 = text.IndexOf("01/05/2027 8:30 PM", StringComparison.Ordinal);
        var jan19 = text.IndexOf("01/19/2027 8:30 PM", StringComparison.Ordinal);
        Assert.True(jan5 > 0 && jan19 > jan5);
    }

    [Fact]
    public void SponsorContactAndLiaison_AreFilled_AndOnlineIsStatedWithTheSessionsLink()
    {
        var text = ArrlSessionFormBuilder.Build(Team, [Dec15Evening]);

        Assert.Contains("5. SESSION SPONSOR: Mankato Area Radio Club", text);
        Assert.Contains("Exam Location: Online", text);
        Assert.Contains("Exam Site Address 1: Online Exam", text);
        Assert.Contains("VE Team's website/page: https://hamstudy.org/sessions/MARC/all?includeFull=1", text);
        Assert.Contains("Mankato", text);
        Assert.Contains("56001-9999", text);
        Assert.Contains("NAME: Mike Wills", text);
        Assert.Contains("CALL SIGN (if any): WX0MIK", text);
        Assert.Contains("PHONE: (507) 381-4969", text);
        Assert.Contains("EMAIL ADDRESS (optional): wx0mik@gmail.com", text);
        Assert.Contains("8. VE TEAM LIAISON:     Same as Contact Person?  YES", text);
    }

    [Fact]
    public void NoSessions_IsRefusedRatherThanProducingABlankForm()
    {
        Assert.Throws<ArgumentException>(() => ArrlSessionFormBuilder.Build(Team, []));
    }

    [Fact]
    public void MissingSettings_AreListedSoTheFormIsNotSentHalfEmpty()
    {
        var missing = ArrlSessionFormBuilder.MissingSettings(Team with { Sponsor = null, ContactPhone = " ", ContactName = "Mike Wills" });

        Assert.Equal(["Sponsor", "Contact phone"], missing);
        Assert.Empty(ArrlSessionFormBuilder.MissingSettings(Team));
    }
}
