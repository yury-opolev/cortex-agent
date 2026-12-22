using System.Collections.Concurrent;
using System.Threading.Channels;
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

/// <summary>In-memory <see cref="IDialogSocket"/>: the test plays cortex-dialog.</summary>
internal sealed class FakeDialogSocket : IDialogSocket
{
    private readonly Channel<DialogFrame?> incoming = Channel.CreateUnbounded<DialogFrame?>();

    public ConcurrentQueue<DialogFrame> Sent { get; } = new();

    public Uri? ConnectedTo { get; private set; }

    public Exception? ConnectError { get; init; }

    public bool Disposed { get; private set; }

    public Exception? DisposeError { get; init; }

    public IReadOnlyList<DialogMessage> SentMessages
        => [.. this.Sent.Where(frame => frame.IsText).Select(frame => DialogClient.Parse(frame.Data.Span)!)];

    public IReadOnlyList<byte[]> SentAudio => [.. this.Sent.Where(frame => !frame.IsText).Select(frame => frame.Data.ToArray())];

    public Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        if (this.ConnectError is { } error)
        {
            return Task.FromException(error);
        }

        this.ConnectedTo = uri;
        return Task.CompletedTask;
    }

    public Task SendAsync(DialogFrame frame, CancellationToken ct)
    {
        this.Sent.Enqueue(frame);
        return Task.CompletedTask;
    }

    public async Task<DialogFrame?> ReceiveAsync(CancellationToken ct)
        => await this.incoming.Reader.ReadAsync(ct).ConfigureAwait(false);

    public void Receive(DialogMessage message) => this.ReceiveJson(DialogClient.Serialize(message));

    public void ReceiveJson(string json) => this.incoming.Writer.TryWrite(DialogFrame.Json(json));

    public void ReceiveAudio(byte[] pcm) => this.incoming.Writer.TryWrite(DialogFrame.Pcm(pcm));

    public void Close() => this.incoming.Writer.TryWrite(null);

    public ValueTask DisposeAsync()
    {
        this.Disposed = true;
        return this.DisposeError is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
    }
}

/// <summary>Polls a condition that background loops make true.</summary>
internal static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(10);
        }
    }
}
