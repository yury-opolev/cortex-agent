using Cortex.Contained.Contracts.Config;

namespace Cortex.Contained.Bridge.Tenants;

/// <summary>The Discord ids a tenant needs for a voice handler.</summary>
internal readonly record struct TenantVoiceIds(ulong GuildId, ulong VoiceChannelId, ulong LinkedUserId)
{
    /// <summary>The tenant's voice ids, or null when it is disabled or an id is missing or not a number.</summary>
    public static TenantVoiceIds? From(TenantConfig tenant)
    {
        if (!tenant.Enabled)
        {
            return null;
        }

        return ulong.TryParse(tenant.DiscordGuildId, out var guildId)
            && ulong.TryParse(tenant.DiscordVoiceChannelId, out var voiceChannelId)
            && ulong.TryParse(tenant.DiscordUserId, out var linkedUserId)
                ? new TenantVoiceIds(guildId, voiceChannelId, linkedUserId)
                : null;
    }
}
