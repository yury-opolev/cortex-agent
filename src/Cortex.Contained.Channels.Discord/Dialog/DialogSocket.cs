using System.Net.WebSockets;
using System.Text;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>One whole WebSocket message: protocol JSON (text) or PCM (binary).</summary>
internal readonly record struct DialogFrame(bool IsText, ReadOnlyMemory<byte> Data)
{
    public static DialogFrame Json(string json) => new(true, Encoding.UTF8.GetBytes(json));

    public static DialogFrame Pcm(ReadOnlyMemory<byte> pcm) => new(false, pcm);
}

/// <summary>The WebSocket to cortex-dialog, as <see cref="DialogClient"/> uses it (faked in tests).</summary>
internal interface IDialogSocket : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, CancellationToken ct);

    Task SendAsync(DialogFrame frame, CancellationToken ct);

    /// <summary>The next whole message, or null once the peer closed the connection.</summary>
    Task<DialogFrame?> ReceiveAsync(CancellationToken ct);

    /// <summary>Closes the connection to a peer that failed authentication (policy violation). Never throws.</summary>
    Task RejectAsync(CancellationToken ct);
}

/// <summary>Production <see cref="IDialogSocket"/> over <see cref="ClientWebSocket"/>.</summary>
internal sealed class ClientDialogSocket : IDialogSocket
{
    private readonly ClientWebSocket socket = new();
    private readonly byte[] chunk = new byte[16 * 1024];

    public Task ConnectAsync(Uri uri, CancellationToken ct) => this.socket.ConnectAsync(uri, ct);

    public Task SendAsync(DialogFrame frame, CancellationToken ct)
        => this.socket.SendAsync(
            frame.Data,
            frame.IsText ? WebSocketMessageType.Text : WebSocketMessageType.Binary,
            endOfMessage: true,
            ct).AsTask();

    public async Task<DialogFrame?> ReceiveAsync(CancellationToken ct)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var result = await this.socket.ReceiveAsync(this.chunk.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(this.chunk, 0, result.Count);
            if (result.EndOfMessage)
            {
                return new DialogFrame(result.MessageType == WebSocketMessageType.Text, message.ToArray());
            }
        }
    }

    public async Task RejectAsync(CancellationToken ct)
    {
        try
        {
            await this.socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "authentication failed", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or OperationCanceledException)
        {
            // Already closed or aborted (a handshake timeout aborts the socket).
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.socket.State == WebSocketState.Open)
        {
            try
            {
                await this.socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // The peer is already gone; nothing to close.
            }
        }

        this.socket.Dispose();
    }
}
