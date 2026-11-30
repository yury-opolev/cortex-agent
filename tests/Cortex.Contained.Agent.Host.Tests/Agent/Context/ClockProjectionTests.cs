using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class ClockProjectionTests
{
    [Fact]
    public async Task RenderAsync_KnownChannel_LabelsItAndTheVoiceFlag()
    {
        var section = await new ClockProjection().RenderAsync(StateTestKit.Context("discord-dm", isVoice: true), 200, CancellationToken.None);

        Assert.NotNull(section);
        Assert.Equal("clock", section.Name);
        Assert.Equal("channel: Discord (direct message) (discord-dm)\nvoice: yes", section.Body);
    }

    [Fact]
    public async Task RenderAsync_NoChannel_SaysNone()
    {
        var section = await new ClockProjection().RenderAsync(StateTestKit.Context(channelId: null), 200, CancellationToken.None);

        Assert.Equal("channel: none\nvoice: no", section!.Body);
    }
}
