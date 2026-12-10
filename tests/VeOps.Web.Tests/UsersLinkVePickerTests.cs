using Xunit;
using VeOps.Core.Entities;

namespace VeOps.Web.Tests;

/// <summary>
/// Admin → Users (2026-12-10). A login's call sign now comes from its linked VE record, so an admin must
/// be able to link one by choosing it — not only when a call-sign match is suggested, which needs a call
/// sign typed on the login first. The separate "Set call sign" editor is gone: it was a second copy of
/// what the VE record already holds.
/// </summary>
public class UsersLinkVePickerTests
{
    [Fact]
    public async Task UsersPage_OffersALinkToVeRecordPicker_AndNoLongerASetCallSignEditor()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync("/Admin/Users");

        Assert.Contains("Link to VE record", html);
        Assert.DoesNotContain("Set call sign", html);
        Assert.DoesNotContain("SetCallSign", html);
    }
}
