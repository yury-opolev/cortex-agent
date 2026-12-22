using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogOutageTests
{
    [Fact]
    public void AnOutage_SpeaksOnce_RestartsOnTheFirstAndFourthFailure_AndBacksOff()
    {
        var outage = new DialogOutage();

        var steps = Enumerable.Range(0, DialogOutage.Delays.Length).Select(_ => outage.Next(stable: false)).ToList();

        Assert.Equal([true, false, false, false, false, false, false, false], steps.Select(s => s.SpeakNotice));
        Assert.Equal([true, false, false, true, false, false, false, false], steps.Select(s => s.Restart));
        Assert.Equal(DialogOutage.Delays, steps.Select(s => s.Delay));
        Assert.True(outage.Next(stable: false).GiveUp);
    }

    [Fact]
    public void AStableConnection_EndsTheOutage()
    {
        var outage = new DialogOutage();
        outage.Next(stable: false);
        outage.Next(stable: false);

        var step = outage.Next(stable: true);

        Assert.True(step.SpeakNotice);
        Assert.Equal(DialogOutage.Delays[0], step.Delay);
    }
}
