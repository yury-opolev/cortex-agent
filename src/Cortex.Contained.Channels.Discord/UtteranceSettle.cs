namespace Cortex.Contained.Channels.Discord;

/// <summary>Lets the arbiter restore the phase of a committed utterance that was not dispatched.</summary>
internal static class UtteranceSettle
{
    public static async Task AfterAsync(VoiceTurnArbiter? arbiter, Task processing)
    {
        try
        {
            await processing.ConfigureAwait(false);
        }
        finally
        {
            arbiter?.OnUtteranceSettled();
        }
    }
}
