using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogHandshakeTests
{
    private readonly FakeTimeProvider time = new();

    private Task<string?> AuthenticateAsync(FakeDialogSocket socket, string? key = FakeDialogSocket.TestKey)
        => DialogHandshake.AuthenticateAsync(socket, key, this.time, CancellationToken.None);

    [Fact]
    public async Task BothSidesProveTheKey()
    {
        var socket = new FakeDialogSocket();

        Assert.Null(await this.AuthenticateAsync(socket));

        var hello = Assert.IsType<AuthHelloMessage>(socket.Handshake.First());
        Assert.Matches("^[0-9a-f]{64}$", hello.NonceB);
        var proof = Assert.IsType<AuthProofMessage>(socket.Handshake.Last());
        Assert.Equal(FakeDialogSocket.Proof(FakeDialogSocket.TestKey, "bridge", FakeDialogSocket.NonceS, hello.NonceB), proof.MacB);
        Assert.False(socket.Rejected);
    }

    [Fact]
    public async Task EveryConnectionUsesAFreshNonce()
    {
        var first = new FakeDialogSocket();
        var second = new FakeDialogSocket();

        await this.AuthenticateAsync(first);
        await this.AuthenticateAsync(second);

        Assert.NotEqual(first.Handshake.First(), second.Handshake.First());
    }

    [Fact]
    public void ProofMatchesTheSidecarVector()
    {
        // The same vector is asserted in lib/cortex-dialog/tests/test_auth.py.
        Assert.Equal(
            "6a3351844e6e1ff1bbefb2c4ce31c6a31e7af7288c4f22ca9c848473aad1be72",
            FakeDialogSocket.Proof(FakeDialogSocket.TestKey, "sidecar", new string('a', 64), new string('b', 64)));
    }

    [Fact]
    public async Task PeerWithAnotherKeyIsRejected_AndGetsNoProof()
    {
        var socket = new FakeDialogSocket { Key = new string('f', 64) };

        Assert.Equal("bad-proof", await this.AuthenticateAsync(socket));

        Assert.IsType<AuthHelloMessage>(Assert.Single(socket.Handshake));
        Assert.True(socket.Rejected);
    }

    [Theory]
    [InlineData("""{"type":"user_turn","turnId":"t1","text":"open the door"}""")]
    [InlineData("""{"type":"auth_proof"}""")]
    [InlineData("""{"type":"auth_proof","nonceS":"short","macS":"00"}""")]
    [InlineData("not json")]
    public async Task AnyOtherAnswerIsRejected(string answer)
    {
        var socket = new FakeDialogSocket { AutoAuth = false };
        socket.ReceiveJson(answer);

        Assert.Equal("bad-proof", await this.AuthenticateAsync(socket));

        Assert.True(socket.Rejected);
    }

    [Fact]
    public async Task ClosedByThePeerIsRejected()
    {
        var socket = new FakeDialogSocket { AutoAuth = false };
        socket.Close();

        Assert.Equal("closed", await this.AuthenticateAsync(socket));
    }

    [Fact]
    public async Task SilentPeerTimesOutAfterThreeSeconds()
    {
        var socket = new FakeDialogSocket { AutoAuth = false };
        var authentication = this.AuthenticateAsync(socket);
        this.time.Advance(TimeSpan.FromSeconds(2.9));
        Assert.False(authentication.IsCompleted);

        this.time.Advance(TimeSpan.FromSeconds(0.2));

        Assert.Equal("timeout", await authentication.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(socket.Rejected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-hex")]
    public async Task WithoutAUsableKeyNothingIsSent(string? key)
    {
        var socket = new FakeDialogSocket();

        Assert.Equal("no-key", await this.AuthenticateAsync(socket, key));

        Assert.Empty(socket.Handshake);
        Assert.True(socket.Rejected);
    }
}
