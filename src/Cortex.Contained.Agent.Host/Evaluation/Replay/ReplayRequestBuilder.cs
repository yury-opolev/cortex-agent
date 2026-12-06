using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Context window and max output of a candidate model.</summary>
public sealed record ReplayModelLimits(int ContextWindow, int MaxOutputTokens);

/// <summary>Everything today's prompt is built from (the live stores and switches, read at build time).</summary>
public sealed record ReplayPromptEnvironment(
    Func<CancellationToken, Task<string>> Personality,
    SelfNotesStore? SelfNotes,
    SkillRegistry? Skills,
    SystemPromptStore? SystemPrompts,
    HistoryToolsSwitch? HistoryTools,
    IOptionsMonitor<ImageAgingConfig> ImageAging,
    IOptionsMonitor<StateSnapshotConfig> StateSnapshot,
    IEventLog Events,
    TimeZoneInfo Zone,
    bool StampEnabled,
    Func<bool> NotifyNote,
    Func<bool> GroundingNote,
    Func<bool> MemoryNote);

/// <summary>What one request is built from: the point, the configuration and the reconstructed state.</summary>
public sealed record ReplayRequestInput(
    DecisionPoint Point,
    ReplayConfiguration Configuration,
    IReadOnlyList<LlmMessage> Window,
    ConversationDigest? Digest,
    ReplayWorkingMemoryInput? WorkingMemory,
    string Extras,
    ReplayModelLimits Limits);

/// <summary>The reconstructed working memory of a point and how it is shown: the version, its profile and the private channels.</summary>
public sealed record ReplayWorkingMemoryInput(ReplayWorkingMemoryState State, ReplayWorkingMemoryProfile Profile, IReadOnlyList<string> PrivateChannels);

/// <summary>The messages sent and the blocks the model saw (the hygiene check needs them).</summary>
public sealed record ReplayRequest(IReadOnlyList<LlmMessage> Messages, string? StateBlock, string? WorkingMemoryBlock);

/// <summary>
/// Builds the request Emma would have built at a decision point under a setting, through the real
/// <see cref="PromptAssembler"/> (system prompt, digest at [1], prepared and stamped history, state tail) with every
/// input stopped at the point: an owner clock fixed at the point, the reconstructed digest in an in-memory digest
/// store, the state snapshot from the clock and the deliveries before the point (<see cref="AsOfEventLog"/>). The
/// setting adds its system-prompt extras. Working memory goes through the shipped path too: the reconstructed version
/// sits in an in-memory store behind the shipped <see cref="WorkingMemoryTail"/>, so the assembler adds the shipped
/// system-prompt note, renders the block with the shipped renderer, composes it ahead of the state snapshot
/// (<see cref="StateTailRenderer.Compose"/>) and places it (<see cref="TailPlacer"/>): after the owner's message, or —
/// for <see cref="TailPlacement.Before"/> — as a separate user item ahead of it.
/// </summary>
public sealed class ReplayRequestBuilder
{    private readonly ReplayPromptEnvironment environment;

    public ReplayRequestBuilder(ReplayPromptEnvironment environment)
    {
        this.environment = environment;
    }

    public async Task<ReplayRequest> BuildAsync(ReplayRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var env = this.environment;
        var point = input.Point;
        var setting = input.Configuration.Setting;
        var personality = await env.Personality(cancellationToken).ConfigureAwait(false);
        var clock = new OwnerClock(new FixedTimeProvider(point.At), env.Zone, env.StampEnabled);
        var snapshots = new StateSnapshotBuilder(
            [new ClockProjection(), new DeliveriesProjection(new AsOfEventLog(env.Events, point.At), env.StateSnapshot)],
            env.StateSnapshot,
            TimeProvider.System,
            NullLogger<StateSnapshotBuilder>.Instance);
        var workingMemory = setting.HasWorkingMemory && input.WorkingMemory is { } shown
            ? new WorkingMemoryTail(
                new ReplayWorkingMemoryStore(shown.State),
                () => new WorkingMemoryOptions
                {
                    Enabled = true,
                    MaxThreads = shown.Profile.MaxThreads,
                    ThreadTtlHours = shown.Profile.ThreadTtlHours,
                    PrivateChannels = string.Join('|', shown.PrivateChannels),
                    TailPlacement = setting.Placement == TailPlacement.Before ? Cortex.Contained.Agent.Host.Agent.Context.TailPlacement.Before : Cortex.Contained.Agent.Host.Agent.Context.TailPlacement.After,
                },
                NullLogger<WorkingMemoryTail>.Instance)
            : null;
        var digests = new InMemoryConversationDigestStore();
        if (input.Digest is { } digest)
        {
            await digests.TryWriteDigestAsync(digest with { ConversationId = point.ConversationId, Version = 1 }, 0, cancellationToken).ConfigureAwait(false);
        }

        var assembler = new PromptAssembler(
            () => personality,
            new ReplayModelProvider(input.Configuration.Model, input.Limits),
            env.ImageAging,
            NullLogger<PromptAssembler>.Instance,
            env.SelfNotes,
            env.Skills,
            imageDescriber: null,
            env.SystemPrompts,
            env.HistoryTools,
            clock,
            snapshots,
            digests,
            env.NotifyNote,
            env.GroundingNote,
            env.MemoryNote,
            workingMemory);
        using var session = new AgentSession(point.ConversationId) { SystemPromptSuffix = Suffix(input.Extras) };
        foreach (var message in input.Window)
        {
            session.AddMessage(message);
        }

        session.AddMessage(new LlmMessage { Role = "user", Content = point.OwnerMessage, Timestamp = point.At });
        var prepared = await assembler.BuildPromptAsync(session, cancellationToken, point.ChannelId, IsVoice(point.ChannelId)).ConfigureAwait(false);
        var tail = prepared.FindLast(m => m.MessageType == LlmMessageType.StateTail)?.Content;
        return new ReplayRequest(prepared, Between(tail, "<state_snapshot", "</state_snapshot>"), Between(tail, "<working_memory", "</working_memory>"));
    }

    public static bool IsVoice(string channelId) => channelId is "discord-voice" or "voice-default";

    /// <summary>What the setting appends to today's system prompt (its extras), or null for none.</summary>
    internal static string? Suffix(string extras)
    {
        var text = extras.Trim();
        return text.Length == 0 ? null : text;
    }

    // The part of the tail between an opening tag prefix and its closing tag, or null.
    private static string? Between(string? text, string open, string close)
    {
        if (text is null)
        {
            return null;
        }

        var start = text.IndexOf(open, StringComparison.Ordinal);
        var end = text.IndexOf(close, StringComparison.Ordinal);
        return start < 0 || end < start ? null : text[start..(end + close.Length)];
    }
}

/// <summary>The reconstructed working-memory version as the shipped store interface serves it (read-only, in memory).</summary>
internal sealed class ReplayWorkingMemoryStore : IWorkingMemoryStore
{
    private readonly ReplayWorkingMemoryState state;

    public ReplayWorkingMemoryStore(ReplayWorkingMemoryState state)
    {
        this.state = state;
    }

    public Task<WorkingMemoryVersion?> GetLatestWorkingMemoryAsync(CancellationToken cancellationToken) =>
        Task.FromResult(this.state.UpdatedAt is { } updated
            ? new WorkingMemoryVersion(this.state.Version, ReplayWorkingMemoryReflectorAdapter.ToThreads(this.state.Threads), 0, 0, 0, updated)
            : null);

    public Task<bool> TryWriteWorkingMemoryAsync(WorkingMemoryVersion version, int expectedVersion, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The replay working memory is read-only.");

    public Task<int> ClearWorkingMemoryAsync(string reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The replay working memory is read-only.");

    public Task<WorkingMemoryInputRows> ReadWorkingMemoryInputAsync(WorkingMemoryInputQuery query, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The replay working memory is read-only.");
}
/// <summary>The candidate model with its limits, for <see cref="PromptAssembler"/> (trimming and output reserve).</summary>
internal sealed class ReplayModelProvider : IModelProvider
{
    private readonly string model;
    private readonly ReplayModelLimits limits;

    public ReplayModelProvider(string model, ReplayModelLimits limits)
    {
        this.model = model;
        this.limits = limits;
    }

    public string DefaultModel => this.model;

    public string MemoryModel => this.model;

    public int ContextWindow => this.limits.ContextWindow;

    public int MaxOutputTokens => this.limits.MaxOutputTokens;

    public void SetDefaultModel(string model, int contextWindow = 128_000, int maxOutputTokens = 8_192) =>
        throw new NotSupportedException("The replay model is fixed.");

    public void SetMemoryModel(string? model) => throw new NotSupportedException("The replay model is fixed.");
}
