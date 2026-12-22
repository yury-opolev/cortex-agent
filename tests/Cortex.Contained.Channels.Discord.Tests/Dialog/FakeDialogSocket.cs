using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

/// <summary>In-memory <see cref="IDialogSocket"/>: the test plays cortex-dialog.</summary>
internal sealed class FakeDialogSocket : IDialogSocket
{
    private readonly Channel<DialogFrame?> incoming = Channel.CreateUnbounded<DialogFrame?>();

    /// <summary>The key the fake sidecar proves; the default matches the engine tests' Bridge key.</summary>
    public const string TestKey = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";

    public static readonly string NonceS = new('b', 64);

    public string Key { get; init; } = TestKey;

    /// <summary>Answer <c>auth_hello</c> like the sidecar; false: the test plays the handshake itself.</summary>
    public bool AutoAuth { get; init; } = true;

    public bool Rejected { get; private set; }

    /// <summary>The handshake frames the Bridge sent; kept out of <see cref="Sent"/>.</summary>
    public ConcurrentQueue<DialogMessage> Handshake { get; } = new();

    public ConcurrentQueue<DialogFrame> Sent { get; } = new();

    /// <summary>HMAC-SHA256 over "role|first|second", computed independently of the production code.</summary>
    public static string Proof(string keyHex, string role, string first, string second)
        => Convert.ToHexStringLower(HMACSHA256.HashData(
            Convert.FromHexString(keyHex), Encoding.UTF8.GetBytes($"{role}|{first}|{second}")));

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
        if (frame.IsText && DialogClient.Parse(frame.Data.Span) is AuthHelloMessage or AuthProofMessage)
        {
            var message = DialogClient.Parse(frame.Data.Span)!;
            this.Handshake.Enqueue(message);
            if (this.AutoAuth && message is AuthHelloMessage hello)
            {
                this.Receive(new AuthProofMessage { NonceS = NonceS, MacS = Proof(this.Key, "sidecar", hello.NonceB, NonceS) });
            }
        }
        else
        {
            this.Sent.Enqueue(frame);
        }

        return Task.CompletedTask;
    }

    public Task RejectAsync(CancellationToken ct)
    {
        this.Rejected = true;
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
