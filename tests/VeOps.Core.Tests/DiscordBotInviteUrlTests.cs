using VeOps.Core.Discord;
using Xunit;

namespace VeOps.Core.Tests;

public class DiscordBotInviteUrlTests
{
    [Fact]
    public void TheLink_AddsTheBot_WithThePermissionsTheAppUses()
    {
        var url = new DiscordOptions { ClientId = "1234567890" }.BotInviteUrl;

        // Create Events (1<<44) + Manage Events (1<<33) + Send Messages (1<<11) + View Channel (1<<10).
        Assert.Equal(
            "https://discord.com/oauth2/authorize?client_id=1234567890&scope=bot&permissions=17600775982080", url);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]
    [InlineData("not-an-id")]
    [InlineData("123&redirect_uri=https://example.com")]
    public void NoUsableClientId_NoLink(string clientId) =>
        Assert.Null(new DiscordOptions { ClientId = clientId }.BotInviteUrl);
}
