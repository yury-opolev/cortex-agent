namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Serializes frame writes from more than one producer onto one <see cref="IAudioOutSink"/>: with
/// the Pipecat engine both the <see cref="VoiceOutPipeline"/> (greeting, notices) and the
/// dialog engine's reply audio write to the same Discord stream, which allows one writer at a time.
/// Whole utterances are kept apart by <see cref="Dialog.LocalSpeechTurns"/>.
/// Disposing it disposes the wrapped sink (the pipeline owns the session's sink).
/// </summary>
internal sealed class SharedAudioOutSink : IAudioOutSink
{
    private readonly IAudioOutSink inner;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile bool disposed;

    public SharedAudioOutSink(IAudioOutSink inner)
    {
        this.inner = inner;
    }

    public bool IsAvailable => !this.disposed && this.inner.IsAvailable;

    public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (this.disposed)
        {
            return;
        }

        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.inner.WriteFrameAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    public async ValueTask FlushAsync(CancellationToken ct)
    {
        if (this.disposed)
        {
            return;
        }

        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.inner.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        await this.inner.DisposeAsync().ConfigureAwait(false);
    }
}
