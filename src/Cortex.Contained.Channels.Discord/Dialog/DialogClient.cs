using System.Text.Json;
using System.Threading.Channels;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>Receives what cortex-dialog sends: control messages and reply audio.</summary>
internal interface IDialogHandler
{
    Task OnMessageAsync(DialogMessage message);

    Task OnAudioAsync(ReadOnlyMemory<byte> pcm);
}

/// <summary>
/// The protocol over one connected <see cref="IDialogSocket"/>. Everything sent goes through one
/// queue drained by a single loop: a WebSocket allows one send at a time, and agent text must keep
/// its order. Posting never blocks the caller (the streaming dispatcher, the microphone pump).
/// </summary>
internal sealed class DialogClient
{
    private readonly IDialogSocket socket;
    private readonly Channel<DialogFrame> outbound = Channel.CreateUnbounded<DialogFrame>(
        new UnboundedChannelOptions { SingleReader = true });

    public DialogClient(IDialogSocket socket)
    {
        this.socket = socket;
    }

    public void Post(DialogMessage message) => this.outbound.Writer.TryWrite(DialogFrame.Json(Serialize(message)));

    public void PostAudio(ReadOnlyMemory<byte> pcm) => this.outbound.Writer.TryWrite(DialogFrame.Pcm(pcm));

    /// <summary>Sends and receives until the peer closes the socket or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(IDialogHandler handler, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sending = this.SendLoopAsync(stop.Token);
        try
        {
            while (await this.socket.ReceiveAsync(stop.Token).ConfigureAwait(false) is { } frame)
            {
                await DispatchAsync(frame, handler).ConfigureAwait(false);
            }
        }
        finally
        {
            this.outbound.Writer.TryComplete();
            await stop.CancelAsync().ConfigureAwait(false);
            await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal static string Serialize(DialogMessage message)
        => JsonSerializer.Serialize(message, DialogJsonContext.Default.DialogMessage);

    /// <summary>A text frame's message, or null when it is malformed or of an unknown type.</summary>
    internal static DialogMessage? Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return JsonSerializer.Deserialize(utf8, DialogJsonContext.Default.DialogMessage);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static Task DispatchAsync(DialogFrame frame, IDialogHandler handler)
    {
        if (!frame.IsText)
        {
            return handler.OnAudioAsync(frame.Data);
        }

        return Parse(frame.Data.Span) is { } message ? handler.OnMessageAsync(message) : Task.CompletedTask;
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        await foreach (var frame in this.outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await this.socket.SendAsync(frame, ct).ConfigureAwait(false);
        }
    }
}
