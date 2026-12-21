namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>What to do after a connection to cortex-dialog failed or ended while the voice session lives.</summary>
internal readonly record struct OutageStep(bool SpeakNotice, bool Restart, TimeSpan Delay, bool GiveUp);

/// <summary>
/// The engine's retry plan while cortex-dialog is unreachable (spec §6). There is no legacy fallback:
/// the first failure of an outage plays the spoken notice and restarts the sidecar; retries back off
/// (<see cref="Delays"/>), restarting it once more on the fourth; after the last the session stops
/// trying until the owner joins again. A connection that stayed up for <see cref="StableAfter"/> ends
/// the outage, so a crash loop of short connections counts as one outage.
/// </summary>
internal sealed class DialogOutage
{
    internal static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
    ];

    private int failures;

    /// <summary>The next step after a connection ended; <paramref name="stable"/>: it had stayed up for <see cref="StableAfter"/>.</summary>
    public OutageStep Next(bool stable)
    {
        if (stable)
        {
            this.failures = 0;
        }

        this.failures++;
        if (this.failures > Delays.Length)
        {
            return new OutageStep(SpeakNotice: false, Restart: false, TimeSpan.Zero, GiveUp: true);
        }

        return new OutageStep(this.failures == 1, this.failures is 1 or 4, Delays[this.failures - 1], GiveUp: false);
    }
}
