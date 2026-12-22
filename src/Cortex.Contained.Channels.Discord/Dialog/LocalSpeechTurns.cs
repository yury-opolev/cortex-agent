namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// One source owns the voice output for a whole utterance: while the handler's own TTS pipeline is speaking
/// (the greeting before the sidecar connected, a notice), the engine holds the sidecar's audio and its own
/// <c>speak</c> requests, because <see cref="SharedAudioOutSink"/> would interleave the two frame by frame.
/// </summary>
internal sealed class LocalSpeechTurns(VoiceEngineContext context)
{
    /// <summary>The longest wait for the local pipeline; a disposed or stuck one must not silence the engine.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private Task tail = Task.CompletedTask;

    public async Task WaitAsync(CancellationToken ct)
    {
        var drained = context.Handler.LocalSpeechDrained();
        if (drained.IsCompleted)
        {
            return;
        }

        try
        {
            await drained.WaitAsync(Limit, context.Time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Speak anyway.
        }
    }

    /// <summary>Runs <paramref name="send"/> once the local speech is over, after everything queued here before it.</summary>
    public void Run(Action send, CancellationToken ct)
    {
        lock (this.gate)
        {
            if (this.tail.IsCompleted && context.Handler.LocalSpeechDrained().IsCompleted)
            {
                send();
                return;
            }

            this.tail = this.RunAfterAsync(this.tail, send, ct);
        }
    }

    private async Task RunAfterAsync(Task previous, Action send, CancellationToken ct)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await this.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // Session over.
        }

        send();
    }
}
