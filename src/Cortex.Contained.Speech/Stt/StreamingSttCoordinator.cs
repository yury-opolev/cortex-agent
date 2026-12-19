namespace Cortex.Contained.Speech.Stt;

/// <summary>
/// Small dispatcher that decides between streaming STT (per-frame feed with
/// a LocalAgreement-stabilized final transcription) and batch STT (single
/// TranscribeAsync call on the full utterance). Callers hold one of these
/// per utterance and forward frames as audio arrives, then call
/// <see cref="FinalizeAsync"/> on silence / turn-end.
/// </summary>
/// <remarks>
/// The coordinator is intentionally dependency-injection friendly and free
/// of channel-specific concerns — both Discord voice and local voice can
/// reuse it.
/// </remarks>
public sealed class StreamingSttCoordinator
{
    /// <summary>Whole-finalization budget (gate wait + decode); above the 60 s sidecar HttpClient timeout so a hung sidecar is reported by the client first.</summary>
    public static readonly TimeSpan DefaultFinalizationBudget = TimeSpan.FromSeconds(90);

    private readonly ISpeechToText batchStt;
    private readonly IStreamingSpeechToText? streamingStt;
    private readonly TimeSpan finalizationBudget;

    /// <summary>
    /// Creates a coordinator.
    /// </summary>
    /// <param name="batchStt">Batch STT used when <paramref name="useStreaming"/>
    /// is false OR no streaming STT is available.</param>
    /// <param name="streaming">Optional streaming STT. May be null if
    /// streaming is not configured in the host.</param>
    /// <param name="finalizationBudget">Upper bound for one <see cref="FinalizeAsync"/>; null uses <see cref="DefaultFinalizationBudget"/>.</param>
    /// <param name="useStreaming">Feature flag. Only takes effect when
    /// <paramref name="streaming"/> is also non-null — otherwise the
    /// coordinator silently falls back to batch.</param>
    public StreamingSttCoordinator(
        ISpeechToText batchStt,
        IStreamingSpeechToText? streaming,
        bool useStreaming,
        TimeSpan? finalizationBudget = null)
    {
        this.finalizationBudget = finalizationBudget ?? DefaultFinalizationBudget;
        this.batchStt = batchStt ?? throw new ArgumentNullException(nameof(batchStt));
        this.streamingStt = streaming;
        this.IsStreaming = useStreaming && streaming is not null;
    }

    /// <summary>
    /// True when the coordinator will route frames to the streaming backend.
    /// False when falling back to batch mode (either by config or because no
    /// streaming STT was provided).
    /// </summary>
    public bool IsStreaming { get; }

    /// <summary>
    /// Forward a single 16kHz mono 16-bit PCM frame to the streaming STT.
    /// No-op in batch mode so callers can invoke unconditionally.
    /// </summary>
    public void FeedFrame16k(ReadOnlySpan<byte> pcm16kMono)
    {
        if (this.IsStreaming)
        {
            this.streamingStt!.AcceptAudio(pcm16kMono);
        }
    }

    /// <summary>Position marking the end of the current utterance; take it when the utterance is cut. 0 in batch mode.</summary>
    public long MarkUtteranceEnd() => this.IsStreaming ? this.streamingStt!.BytesAccepted : 0;

    /// <summary>
    /// Drops the audio of an utterance that will never be finalized (too quiet, or captured for
    /// enrollment) up to <paramref name="mark"/>, so it cannot prefix the next one. Audio accepted
    /// after the mark is kept, so running late is safe. No-op in batch mode.
    /// </summary>
    public void DiscardUtterance(long mark)
    {
        if (this.IsStreaming)
        {
            this.streamingStt!.DiscardThrough(mark);
        }
    }

    /// <summary>
    /// Finalize the current utterance. In streaming mode, asks the streaming STT for its
    /// final result; that call detaches the utterance itself, so audio fed meanwhile is
    /// kept for the next one (no Reset here). In batch mode, runs a single TranscribeAsync
    /// on <paramref name="pcm16kFullUtterance"/>. The whole call is bounded by the
    /// finalization budget (<see cref="TimeoutException"/>); caller cancellation surfaces as
    /// <see cref="OperationCanceledException"/>. Returns null when no speech was recognized.
    /// </summary>
    public async Task<string?> FinalizeAsync(byte[] pcm16kFullUtterance, CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(this.finalizationBudget);
        try
        {
            if (this.IsStreaming)
            {
                var text = await this.streamingStt!.GetFinalResultAsync(budget.Token).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }

            return await this.batchStt.TranscribeAsync(pcm16kFullUtterance, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException($"STT finalization exceeded its {this.finalizationBudget.TotalSeconds:0}s budget.");
        }
    }
}
