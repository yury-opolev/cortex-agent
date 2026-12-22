using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Configuration;

namespace Cortex.Contained.Bridge.Channels;

/// <summary>
/// Builds <see cref="DiscordChannelOptions"/> from the YAML <c>channels.discord.settings</c>,
/// falling back to <c>Discord:&lt;Key&gt;</c> in <see cref="IConfiguration"/> (environment,
/// appsettings). Unparseable values keep the documented defaults.
/// </summary>
internal sealed class DiscordChannelOptionsReader
{
    private readonly IReadOnlyDictionary<string, string> settings;
    private readonly IConfiguration configuration;

    private DiscordChannelOptionsReader(IReadOnlyDictionary<string, string> settings, IConfiguration configuration)
    {
        this.settings = settings;
        this.configuration = configuration;
    }

    /// <param name="settings">The channel's YAML settings.</param>
    /// <param name="configuration">The <c>Discord:</c> fallback.</param>
    /// <param name="botToken">The bot token.</param>
    /// <param name="legacyVoiceEngine">Told when <c>VoiceEngine: legacy</c> is still configured (default: one warning in the Bridge log).</param>
    public static DiscordChannelOptions Read(
        IReadOnlyDictionary<string, string> settings, IConfiguration configuration, string botToken, Action? legacyVoiceEngine = null)
    {
        var reader = new DiscordChannelOptionsReader(settings, configuration);
        if (string.Equals(reader.Raw("VoiceEngine", "Voice:Engine")?.Trim(), "legacy", StringComparison.OrdinalIgnoreCase))
        {
            (legacyVoiceEngine ?? WarnLegacyVoiceEngine)();
        }

        return new DiscordChannelOptions
        {
            BotToken = botToken,
            DmVoiceTranscription = reader.Bool("DmVoiceTranscription", fallback: false),
            DmVoiceReplyMode = reader.Raw("DmVoiceReplyMode") ?? "text",
            EnableVoiceDaveEncryption = reader.Bool("EnableVoiceDaveEncryption", fallback: true),
            OutputGain = reader.Gain("OutputGain"),
            DialogUri = Uri.TryCreate(reader.Raw("DialogUrl", "Voice:DialogUrl"), UriKind.Absolute, out var dialogUri)
                ? dialogUri
                : DiscordChannelOptions.DefaultDialogUri,
        };
    }

    private static void WarnLegacyVoiceEngine()
        => Serilog.Log.Warning("Discord voice engine 'legacy' was removed; using pipecat (cortex-dialog). Remove VoiceEngine from the Discord settings.");

    private string? Raw(string settingsKey, string? configurationKey = null)
        => this.settings.GetValueOrDefault(settingsKey) ?? this.configuration[$"Discord:{configurationKey ?? settingsKey}"];

    private bool Bool(string key, bool fallback) => bool.TryParse(this.Raw(key), out var value) ? value : fallback;

    private float Gain(string key)
        => float.TryParse(this.Raw(key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gain)
            && float.IsFinite(gain) && gain >= 0f
                ? gain
                : 1.0f;
}
