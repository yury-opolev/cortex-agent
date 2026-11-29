using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class DigestKindTests
{
    [Fact]
    public void Digest_RoundTripsAndBypassesPolicy()
    {
        Assert.Equal("digest", OutboundKind.Digest.ToWire());
        Assert.Equal(OutboundKind.Digest, OutboundKinds.Parse("digest"));
        Assert.False(OutboundKind.Digest.IsPolicyGated());
        Assert.False(OutboundKind.Digest.IsReportAcknowledged());
        Assert.Equal("proactive", OutboundKind.Digest.Via());
    }

    [Theory]
    [InlineData(OutboundKind.Proactive, true)]
    [InlineData(OutboundKind.Followup, true)]
    [InlineData(OutboundKind.Greeting, false)]
    [InlineData(OutboundKind.Reply, false)]
    [InlineData(OutboundKind.Digest, false)]
    [InlineData(OutboundKind.TaskRecord, false)]
    public void IsGoverned_OnlyProactiveAndFollowup(OutboundKind kind, bool expected)
    {
        Assert.Equal(expected, kind.IsGoverned());
    }

    [Fact]
    public void ExpiryFor_Digest_UsesTheProactiveExpiry()
    {
        Assert.Equal(TimeSpan.FromSeconds(600), new OutboxOptions().ExpiryFor(OutboundKind.Digest, isVoice: false));
    }

    [Fact]
    public void Extra_Urgent_PersistedOnlyWhenTrue()
    {
        Assert.Contains("\"urgent\":true", OutboxExtra.From(OutboxHarness.Proactive("k1") with { Urgent = true }, "m1").Serialize(), StringComparison.Ordinal);
        Assert.DoesNotContain("urgent", OutboxExtra.From(OutboxHarness.Proactive("k2"), "m2").Serialize(), StringComparison.Ordinal);
        Assert.True(OutboxExtra.Deserialize("{\"urgent\":true}").Urgent);
    }

    [Fact]
    public async Task Transport_Digest_IsSentAsAProactiveMessage()
    {
        var client = Substitute.For<IAgentHubClient>();
        client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });
        var transport = new BridgeOutboundTransport(() => client, static () => false, static () => new OutboxOptions(), new FakeTimeProvider());

        var outcome = await transport.SendAsync(
            new OutboxEnvelope("ob_1", OutboundKind.Digest, "discord-dm", null, "corr-1", "While you were away", new OutboxExtra()),
            CancellationToken.None);

        Assert.Equal(TransportResult.Delivered, outcome.Result);
        await client.Received(1).OnProactiveMessage(Arg.Is<ProactiveMessage>(m => m.Text == "While you were away" && m.OutboxId == "ob_1" && m.ChannelId == "discord-dm"));
    }
}
