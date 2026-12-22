using System.Text.Json;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>Polls cortex-dialog's <c>GET /health</c> through the <c>dialog-sidecar</c> HttpClient.</summary>
public sealed class DialogReadinessProbe : IDialogReadinessProbe
{
    internal const string HttpClientName = "dialog-sidecar";
    internal static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(2);

    private readonly IHttpClientFactory httpFactory;

    public DialogReadinessProbe(IHttpClientFactory httpFactory)
    {
        this.httpFactory = httpFactory;
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        poll.CancelAfter(PollTimeout);
        try
        {
            using var response = await this.httpFactory.CreateClient(HttpClientName)
                .GetAsync("/health", poll.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(poll.Token).ConfigureAwait(false),
                cancellationToken: poll.Token).ConfigureAwait(false);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                && status.GetString() == "ok";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
