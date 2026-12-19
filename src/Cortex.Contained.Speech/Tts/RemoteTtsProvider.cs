using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Speech.Tts;

/// <summary>
/// TTS provider backed by the unified <c>uni-voices</c> GPU sidecar
/// (lib/uni-voices). One instance per engine (kokoro / roest-da /
/// silero-v5-russian), all pointed at the same base URL; each sends its engine
/// name in every request. Replaces the in-process KokoroSharp/Silero/Røst
/// providers — a hung or failed GPU inference is now an HTTP timeout/5xx,
/// isolated from the Bridge process.
/// </summary>
/// <remarks>
/// Talks to <c>POST /v1/synthesize/stream</c> which returns chunked little-endian
/// int16 mono PCM at the canonical 48 kHz. <see cref="CheckReadyAsync"/> reads
/// this engine's <c>loaded</c> flag from <c>GET /health</c>; when the sidecar is
/// down or the engine is still warming, <see cref="IsReady"/> is false and
/// <see cref="CompositeTtsEngine"/> falls back to the default-language voice.
/// </remarks>
public sealed partial class RemoteTtsProvider : ITtsProvider
{
    private static readonly TimeSpan MaxBusyRetryDelay = TimeSpan.FromSeconds(1);

    private readonly string engineName;
    private readonly HttpClient http;
    private readonly ILogger<RemoteTtsProvider> logger;
    private readonly List<TtsVoiceInfo> voices;
    private readonly ISpeechSidecarFaultListener? faultListener;
    private readonly SpeechStreamTimeouts streamTimeouts;
    // Optimistically ready so CompositeTtsEngine routes language→engine without a
    // separate probe; a failed/just-down sidecar simply yields no audio for that
    // sentence (no crash). CheckReadyAsync flips this to the live /health state
    // when a readiness probe is wired.
    private volatile bool ready = true;

    public RemoteTtsProvider(
        string engineName,
        HttpClient http,
        ILoggerFactory loggerFactory,
        IReadOnlyList<TtsVoiceInfo> voices,
        ISpeechSidecarFaultListener? faultListener = null,
        SpeechStreamTimeouts? streamTimeouts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineName);
        this.engineName = engineName;
        this.http = http;
        this.logger = loggerFactory.CreateLogger<RemoteTtsProvider>();
        this.voices = [.. voices];
        this.faultListener = faultListener;
        this.streamTimeouts = streamTimeouts ?? SpeechStreamTimeouts.Default;
    }

    /// <inheritdoc />
    public string Name => this.engineName;

    /// <inheritdoc />
    public IReadOnlyList<TtsVoiceInfo> Voices => this.voices;

    /// <inheritdoc />
    public bool IsReady => this.ready;

    /// <summary>
    /// For optional engines that may not be served: unavailable until the first
    /// <see cref="CheckReadyAsync"/> confirms the sidecar loaded them.
    /// </summary>
    public void AssumeUnavailableUntilProbed() => this.ready = false;

    /// <inheritdoc />
    public string StatusDetail => this.ready
        ? $"uni-voices engine '{this.engineName}' ready"
        : $"uni-voices engine '{this.engineName}' not reachable/loaded";

    /// <inheritdoc />
    public AudioFormat OutputFormat => AudioFormat.Silero; // canonical 48 kHz mono 16-bit

    /// <inheritdoc />
    public bool SupportsStreaming => true;

    /// <summary>Polls <c>/health</c>; updates and returns this engine's readiness.</summary>
    public async Task<bool> CheckReadyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await this.http.GetAsync("/health", cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                this.ready = false;
                return false;
            }

            var health = await resp.Content
                .ReadFromJsonAsync<HealthDto>(cancellationToken)
                .ConfigureAwait(false);
            this.ready = health?.Engines is { } engines
                && engines.TryGetValue(this.engineName, out var engine)
                && engine.Loaded;
            return this.ready;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            this.ready = false;
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// A stream that fails part-way is discarded entirely (empty result, fault already
    /// reported) so the caller's fallback can act instead of playing a truncated clip.
    /// </remarks>
    public async Task<byte[]> SynthesizeAsync(
        string text, string voiceName, CancellationToken cancellationToken = default)
    {
        try
        {
            using var buffer = new MemoryStream();
            var noSpeech = false;
            await foreach (var chunk in this.SynthesizeStreamingAsync(text, voiceName, cancellationToken).ConfigureAwait(false))
            {
                noSpeech |= TtsAudio.IsNoSpeech(chunk);
                buffer.Write(chunk);
            }

            return noSpeech && buffer.Length == 0 ? TtsAudio.NoSpeech : buffer.ToArray();
        }
        catch (Exception ex) when (SpeechFaultClassifier.Classify(ex, duringStream: true, cancellationToken) is not null)
        {
            return [];
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Success is reported only when the stream completes with at least one sample and
    /// no dangling byte — not when headers arrive. An empty stream reports a fault and
    /// yields nothing (so a fallback may act); a stream that breaks after audio was
    /// yielded reports a fault and throws, so the caller never replays the prefix.
    /// </remarks>
    public async IAsyncEnumerable<byte[]> SynthesizeStreamingAsync(
        string text, string voiceName,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var resp = await this.PostWithBusyRetryAsync(text, voiceName, cancellationToken).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.NoContent)
        {
            // The sidecar validated the text as unpronounceable: neutral, neither a fault
            // nor a success, and distinguishable from an empty 200 (a fault).
            yield return TtsAudio.NoSpeech;
            yield break;
        }

        if (!resp.IsSuccessStatusCode)
        {
            this.LogSynthFailed((int)resp.StatusCode, this.engineName, voiceName);
            this.faultListener?.OnSidecarFault(SpeechSidecar.Tts, this.engineName, (int)resp.StatusCode);
            yield break;
        }

        // Owned deadlines, distinct from the caller's token: HttpClient.Timeout only covers
        // the wait for headers here, so a stalled body must be cut by us (and reported as a
        // sidecar Timeout), while a caller/barge-in cancel stays neutral.
        var bodyClock = new System.Diagnostics.Stopwatch();
        await using var stream = await this.GuardAsync(
            ct => resp.Content.ReadAsStreamAsync(ct), bodyClock, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[8192];
        byte[]? carry = null; // 0 or 1 leftover byte to keep 16-bit sample alignment
        var totalBytes = 0L;
        while (true)
        {
            var read = await this.GuardAsync(
                ct => stream.ReadAsync(buffer, ct).AsTask(), bodyClock, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            totalBytes += read;
            var total = (carry?.Length ?? 0) + read;
            var combined = new byte[total];
            var offset = 0;
            if (carry is not null)
            {
                combined[0] = carry[0];
                offset = 1;
                carry = null;
            }

            Array.Copy(buffer, 0, combined, offset, read);

            var even = total - (total % 2);
            if (even > 0)
            {
                yield return combined[..even];
            }

            if (total % 2 == 1)
            {
                carry = [combined[total - 1]];
            }
        }

        this.ReportStreamEnd(totalBytes, carry is not null);
    }

    // Success only for a complete, aligned, non-empty stream; an empty 200 is a fault.
    private void ReportStreamEnd(long totalBytes, bool misaligned)
    {
        if (totalBytes == 0 || misaligned)
        {
            this.faultListener?.OnSidecarFault(SpeechSidecar.Tts, this.engineName, SpeechSidecarFaultKind.Stream);
            if (misaligned)
            {
                throw new InvalidDataException($"uni-voices {this.engineName}: audio stream ended mid-sample");
            }

            return;
        }

        this.faultListener?.OnSidecarSuccess(SpeechSidecar.Tts);
    }

    // A busy sidecar (429) is retried once, after its advertised Retry-After capped at one
    // second, and only here: before any audio exists, so a prefix can never be replayed.
    private async Task<HttpResponseMessage> PostWithBusyRetryAsync(
        string text, string voiceName, CancellationToken cancellationToken)
    {
        var resp = await this.SendAsync(this.NewSynthesizeRequest(text, voiceName), cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.TooManyRequests
            || resp.Headers.RetryAfter?.Delta is not { } advertised)
        {
            return resp;
        }

        resp.Dispose();
        var delay = advertised < TimeSpan.Zero ? TimeSpan.Zero : advertised > MaxBusyRetryDelay ? MaxBusyRetryDelay : advertised;
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        return await this.SendAsync(this.NewSynthesizeRequest(text, voiceName), cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage NewSynthesizeRequest(string text, string voiceName) => new(HttpMethod.Post, "/v1/synthesize/stream")
    {
        Content = JsonContent.Create(new SynthesizeDto(this.engineName, voiceName, text, 48000)),
    };

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            return await this.SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await this.http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SpeechFaultClassifier.Report(this.faultListener, SpeechSidecar.Tts, this.engineName, ex, duringStream: false, cancellationToken);
            throw;
        }
    }

    // Deadlines count sidecar reads, not playback/backpressure between yielded chunks.
    private async Task<T> GuardAsync<T>(
        Func<CancellationToken, Task<T>> read,
        System.Diagnostics.Stopwatch bodyClock,
        CancellationToken caller)
    {
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        try
        {
            var remaining = TimeSpan.FromTicks(Math.Max(0, (this.streamTimeouts.Overall - bodyClock.Elapsed).Ticks));
            bodyCts.CancelAfter(remaining < this.streamTimeouts.Idle ? remaining : this.streamTimeouts.Idle);
            if (remaining == TimeSpan.Zero)
            {
                bodyCts.Cancel();
                bodyCts.Token.ThrowIfCancellationRequested();
            }

            bodyClock.Start();
            return await read(bodyCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SpeechFaultClassifier.Report(
                this.faultListener, SpeechSidecar.Tts, this.engineName, ex, duringStream: true, caller);
            throw;
        }
        finally
        {
            bodyClock.Stop();
        }
    }
    /// <inheritdoc />
    public void Dispose()
    {
        // No-op: the HttpClient is owned by IHttpClientFactory / DI.
    }

    private sealed record SynthesizeDto(
        [property: JsonPropertyName("engine")] string Engine,
        [property: JsonPropertyName("voice")] string Voice,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("sampleRate")] int SampleRate);

    private sealed record EngineHealthDto(
        [property: JsonPropertyName("loaded")] bool Loaded);

    private sealed record HealthDto(
        [property: JsonPropertyName("engines")] Dictionary<string, EngineHealthDto>? Engines);

    [LoggerMessage(Level = LogLevel.Warning, Message = "uni-voices /v1/synthesize/stream failed: HTTP {StatusCode} (engine={Engine}, voice={Voice})")]
    private partial void LogSynthFailed(int statusCode, string engine, string voice);
}
