using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>
/// The working-memory block for one prompt build: only when Part A is on, the channel is private, the conversation is
/// not a subagent's and the store can answer without waiting for the storage key. Renders the latest stored version
/// (a turn never waits for a running update). Failures leave the block out.
/// </summary>
public sealed partial class WorkingMemoryTail
{
    private readonly IWorkingMemoryStore store;
    private readonly Func<WorkingMemoryOptions> options;
    private readonly ILogger<WorkingMemoryTail> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the tail source.</summary>
    public WorkingMemoryTail(IWorkingMemoryStore store, Func<WorkingMemoryOptions> options, ILogger<WorkingMemoryTail> logger, IStorageState? storage = null)
    {
        this.store = store;
        this.options = options;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary>Part A is on (the system-prompt note is added).</summary>
    public bool IsEnabled => this.options().Enabled;

    /// <summary>Where the whole tail goes (applies even when Part A is off).</summary>
    public TailPlacement Placement => this.options().TailPlacement;

    /// <summary>The block, or null.</summary>
    public async Task<string?> RenderAsync(string conversationId, string? channelId, DateTimeOffset now, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversationId);
        var current = this.options();
        if (!current.Enabled
            || !current.IsPrivateChannel(channelId)
            || SubagentConversationIds.IsSubagentConversation(conversationId)
            || this.storage is { CanServeWithoutWaiting: false })
        {
            return null;
        }

        try
        {
            var latest = await this.store.GetLatestWorkingMemoryAsync(cancellationToken).ConfigureAwait(false);
            if (latest is not null)
            {
                var unbacked = WorkingMemoryRenderer.CountUnbacked(latest.Threads, now, current.ThreadTtlHours);
                if (unbacked > 0)
                {
                    this.LogUnbackedHidden(conversationId, unbacked);
                }
            }

            return latest is null
                ? null
                : WorkingMemoryRenderer.RenderBlock(latest.Threads, latest.UpdatedAt, now, zone, current.MaxThreads, current.ThreadTtlHours);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogRenderFailed(conversationId, ex.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[working-memory] {ConversationId} {Unbacked} thread(s) not rendered: no owner message backs them")]
    private partial void LogUnbackedHidden(string conversationId, int unbacked);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[working-memory] {ConversationId} block left out: {ErrorType}")]
    private partial void LogRenderFailed(string conversationId, string errorType);
}
