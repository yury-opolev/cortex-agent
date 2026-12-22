namespace Cortex.Contained.Channels.Discord;

/// <summary>The voice handler's reply-completion surface, as <see cref="DiscordChannel"/> drives it.</summary>
internal interface IVoiceReplyTarget
{
    /// <summary>A pre-tool segment completed: speak its pending text, keep the response open.</summary>
    void FlushPendingSentence();

    /// <summary>The final reply completed: speak what is left and end the response.</summary>
    void FlushAccumulator();
}
