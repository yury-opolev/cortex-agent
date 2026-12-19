using System.Text.Json;
using Cortex.Contained.Speech;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Polls the sidecar's <c>GET /health</c> through the same named HttpClients the speech
/// clients use. whisper-stt is ready when <c>loaded</c> is true; uni-voices when it
/// answers 2xx and reports at least one loaded engine (a fatal-context 503 or a
/// still-warming sidecar is not ready).
/// </summary>
public sealed class HttpSidecarReadinessProbe : ISidecarReadinessProbe
{
    internal static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(2);

    private readonly IHttpClientFactory httpFactory;

    public HttpSidecarReadinessProbe(IHttpClientFactory httpFactory)
    {
        this.httpFactory = httpFactory;
    }

    /// <inheritdoc />
    public async Task<bool> IsReadyAsync(SpeechSidecar sidecar, CancellationToken cancellationToken)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        poll.CancelAfter(PollTimeout);
        try
        {
            var client = this.httpFactory.CreateClient(sidecar == SpeechSidecar.Stt ? "stt-sidecar" : "danish-tts");
            using var response = await client.GetAsync("/health", poll.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(poll.Token).ConfigureAwait(false),
                cancellationToken: poll.Token).ConfigureAwait(false);
            return sidecar == SpeechSidecar.Stt ? LoadedFlag(doc.RootElement) : AnyEngineLoaded(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static bool LoadedFlag(JsonElement element)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("loaded", out var loaded)
            && loaded.ValueKind == JsonValueKind.True;

    private static bool AnyEngineLoaded(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("engines", out var engines)
            && engines.ValueKind == JsonValueKind.Object
            && engines.EnumerateObject().Any(e => LoadedFlag(e.Value));
}
