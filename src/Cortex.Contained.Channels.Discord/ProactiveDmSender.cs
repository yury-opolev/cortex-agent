using Cortex.Contained.Speech;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>The Discord side of a proactive voice "ring": the voice invite and the DMs sent to the linked user.</summary>
internal sealed partial class ProactiveDmSender
{
    private readonly DiscordSocketClient client;
    private readonly VoiceHandlerConfig config;
    private readonly ITextToSpeech tts;
    private readonly ILogger logger;
    private readonly TimeSpan inviteTtl;
    private readonly string languageChannelKey;

    public ProactiveDmSender(
        DiscordSocketClient client,
        VoiceHandlerConfig config,
        ITextToSpeech tts,
        ILogger logger,
        TimeSpan inviteTtl,
        string languageChannelKey)
    {
        this.client = client;
        this.config = config;
        this.tts = tts;
        this.logger = logger;
        this.inviteTtl = inviteTtl;
        this.languageChannelKey = languageChannelKey;
    }

    public async Task<string> CreateVoiceInviteAsync(CancellationToken ct)
    {
        var guild = this.client.GetGuild(this.config.GuildId)
            ?? throw new InvalidOperationException($"Guild {this.config.GuildId} not found");
        var channel = guild.GetVoiceChannel(this.config.VoiceChannelId)
            ?? throw new InvalidOperationException($"Voice channel {this.config.VoiceChannelId} not found");

        var invite = await channel.CreateInviteAsync(
            maxAge: (int)this.inviteTtl.TotalSeconds,
            maxUses: 1,
            isTemporary: false,
            isUnique: true).ConfigureAwait(false);
        return invite.Url;
    }

    public async Task SendRingDmAsync(string inviteUrl, CancellationToken ct)
    {
        var user = await this.client.GetUserAsync(this.config.LinkedUserId).ConfigureAwait(false);
        if (user is null)
        {
            this.LogProactiveDmUserMissing(this.config.LinkedUserId);
            return;
        }

        var dm = await user.CreateDMChannelAsync().ConfigureAwait(false);
        await dm.SendMessageAsync(inviteUrl).ConfigureAwait(false);
    }

    public async Task SendVoiceMessageDmAsync(string text, CancellationToken ct)
    {
        var user = await this.client.GetUserAsync(this.config.LinkedUserId).ConfigureAwait(false);
        if (user is null)
        {
            this.LogProactiveDmUserMissing(this.config.LinkedUserId);
            return;
        }

        var dm = await user.CreateDMChannelAsync().ConfigureAwait(false);

        byte[] oggData;
        try
        {
            var pcm = await this.tts.SynthesizeAsync(
                text,
                languageHint: this.config.LanguageStore?.GetCurrent(this.languageChannelKey),
                cancellationToken: ct).ConfigureAwait(false);
            oggData = AudioConverter.EncodeOggOpus(pcm, this.tts.OutputFormat.SampleRate);
        }
        catch (Exception ex)
        {
            this.LogProactiveVoiceDmSynthesisFailed(ex.Message);
            // Fall back to plain-text DM so the message is still delivered.
            await dm.SendMessageAsync(text).ConfigureAwait(false);
            return;
        }

        using var stream = new MemoryStream(oggData);
        await dm.SendFileAsync(stream, "proactive.ogg", text: text).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Proactive DM skipped — Discord user {LinkedUserId} not found (not in a shared guild or blocked the bot)")]
    private partial void LogProactiveDmUserMissing(ulong linkedUserId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Proactive voice-message TTS synthesis failed — falling back to plain-text DM: {ErrorMessage}")]
    private partial void LogProactiveVoiceDmSynthesisFailed(string errorMessage);
}
