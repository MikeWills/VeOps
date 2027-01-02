using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VeOps.Core.Discord;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>"Add the bot to your Discord server" on Team Settings' Connections tab.</summary>
public class DiscordBotInviteLinkTests
{
    [Theory]
    [InlineData(UserRole.SystemAdmin)]
    [InlineData(UserRole.TeamAdmin)]
    public async Task TheLink_ShowsOnlyOnceTheDeploymentHasAClientId(UserRole role)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(role);
        var url = $"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&tab=connections";

        Assert.DoesNotContain("discord.com/oauth2/authorize", await client.GetStringAsync(url));

        var options = factory.Services.GetRequiredService<IOptions<DiscordOptions>>().Value;
        options.ClientId = "1234567890";

        var page = WebUtility.HtmlDecode(await client.GetStringAsync(url));
        Assert.Contains($"href=\"{options.BotInviteUrl}\"", page);
    }
}
