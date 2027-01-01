using System.Globalization;

namespace VeOps.Core.Discord;

public class DiscordOptions
{
    public const string SectionName = "Discord";

    // BotToken comes from user-secrets or environment variables, never from appsettings files.
    // Global/shared across every team by deliberate choice (confirmed with the user) — one bot
    // application is invited into each team's own Discord server; only which Guild it posts to
    // (Team.DiscordGuildId) varies per team. See docs/multi-team.md.
    public string BotToken { get; set; } = "";

    /// <summary>
    /// The bot application's public client ID, from the Discord Developer Portal. Not a secret. Blank
    /// means no invite link is offered: another deployment runs its own bot, so there is no default.
    /// </summary>
    public string ClientId { get; set; } = "";

    // Create Events and Manage Events for session events; View Channel and Send Messages for the
    // channel posts message rules make.
    private const ulong BotPermissions = (1UL << 44) | (1UL << 33) | (1UL << 11) | (1UL << 10);

    /// <summary>
    /// Where a server admin adds the bot to their server; null without a usable client ID. Scope and
    /// permissions are spelled out because a link carrying only the client ID uses the application's
    /// default install settings, which can authorize successfully without adding the bot at all.
    /// </summary>
    public string? BotInviteUrl =>
        ulong.TryParse(ClientId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0
            ? $"https://discord.com/oauth2/authorize?client_id={id}&scope=bot&permissions={BotPermissions}"
            : null;
}
