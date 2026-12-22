using Cortex.Contained.Channels.Discord;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
    /// <param name="unknownVoiceEngine">Told a configured engine name that names no engine (default: a warning in the Bridge log).</param>
    public static DiscordChannelOptions Read(
        IReadOnlyDictionary<string, string> settings, IConfiguration configuration, string botToken, Action<string>? unknownVoiceEngine = null)
    {
        var reader = new DiscordChannelOptionsReader(settings, configuration);
        var voiceEngine = reader.Raw("VoiceEngine", "Voice:Engine");
        if (VoiceEngineOption.IsUnknown(voiceEngine))
        {
            (unknownVoiceEngine ?? WarnUnknownVoiceEngine)(voiceEngine!);
        }

        return new DiscordChannelOptions
        {
            BotToken = botToken,
            DmVoiceTranscription = reader.Bool("DmVoiceTranscription", fallback: false),
            DmVoiceReplyMode = reader.Raw("DmVoiceReplyMode") ?? "text",
            SilenceTimeoutMs = reader.Int("SilenceTimeoutMs", fallback: 1500, minimum: int.MinValue),
            EnableBargeIn = reader.Bool("EnableBargeIn", fallback: true),
            EnableVoiceDaveEncryption = reader.Bool("EnableVoiceDaveEncryption", fallback: true),
            UseStreamingStt = reader.Bool("UseStreamingStt", fallback: true),
            UseTurnDetector = reader.Bool("UseTurnDetector", fallback: true),
            OutputGain = reader.Gain("OutputGain"),
            BargeInOnsetGuardMs = reader.Int("BargeInOnsetGuardMs", fallback: 150, minimum: 0),
            BargeInClassifierMode = Enum.TryParse<BargeInClassifierMode>(reader.Raw("BargeInClassifierMode"), ignoreCase: true, out var mode)
                ? mode
                : BargeInClassifierMode.HeuristicPlusLlm,
            VoiceEngine = VoiceEngineOption.Parse(voiceEngine),
            DialogUri = Uri.TryCreate(reader.Raw("DialogUrl", "Voice:DialogUrl"), UriKind.Absolute, out var dialogUri)
                ? dialogUri
                : DiscordChannelOptions.DefaultDialogUri,
        };
    }

    /// <summary>
    /// The legacy engine's streaming STT and turn detector, resolved (and so built: the LiveKit
    /// turn detector maps a ~400 MB model) only when Discord voice runs the legacy engine.
    /// </summary>
    public static (IStreamingSpeechToText? StreamingStt, ITurnDetector? TurnDetector) LegacyVoiceServices(
        VoiceEngineKind engine, IServiceProvider services)
        => engine == VoiceEngineKind.Legacy
            ? (services.GetService<IStreamingSpeechToText>(), services.GetService<ITurnDetector>())
            : (null, null);

    private static void WarnUnknownVoiceEngine(string value)
        => Serilog.Log.Warning("Unknown Discord voice engine {VoiceEngine} (expected pipecat or legacy); using pipecat", value);

    private string? Raw(string settingsKey, string? configurationKey = null)
        => this.settings.GetValueOrDefault(settingsKey) ?? this.configuration[$"Discord:{configurationKey ?? settingsKey}"];

    private bool Bool(string key, bool fallback) => bool.TryParse(this.Raw(key), out var value) ? value : fallback;

    private int Int(string key, int fallback, int minimum)
        => int.TryParse(this.Raw(key), out var value) && value >= minimum ? value : fallback;

    private float Gain(string key)
        => float.TryParse(this.Raw(key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gain)
            && float.IsFinite(gain) && gain >= 0f
                ? gain
                : 1.0f;
}
