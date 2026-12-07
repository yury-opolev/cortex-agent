using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>
/// The rich system prompt section for one prompt build (experiment switch <c>richSystemPrompt</c>, replay setting S1):
/// only while the switch is on and only on private channels — the same predicate as the memory index, because it lists
/// the owner's personal notes and a guild (or unknown) channel is read by other people. Never waits for the storage key.
/// </summary>
public sealed class RichSystemPromptSection
{
    private readonly RichPromptSnapshot snapshot;
    private readonly Func<bool> enabled;
    private readonly Func<string?, bool> isPrivateChannel;
    private readonly IStorageState? storage;

    /// <summary>Creates the section; <paramref name="enabled"/> reads the effective switch on every build.</summary>
    public RichSystemPromptSection(RichPromptSnapshot snapshot, Func<bool> enabled, Func<string?, bool> isPrivateChannel, IStorageState? storage = null)
    {
        this.snapshot = snapshot;
        this.enabled = enabled;
        this.isPrivateChannel = isPrivateChannel;
        this.storage = storage;
    }

    /// <summary>
    /// The text to append (<see cref="RichPromptContent.Compose"/>; titles only while memory is on), or null when the section
    /// is not in force for this build — switch off, guild or unknown channel, storage locked, snapshot unavailable — so the
    /// caller keeps today's prompt, compact memory index included.
    /// </summary>
    public async Task<string?> RenderAsync(string? channelId, bool memoryEnabled, CancellationToken cancellationToken)
    {
        if (!this.enabled() || !this.isPrivateChannel(channelId) || this.storage is { CanServeWithoutWaiting: false })
        {
            return null;
        }

        var content = await this.snapshot.GetAsync(cancellationToken).ConfigureAwait(false);
        return content?.Compose(memoryEnabled);
    }
}
