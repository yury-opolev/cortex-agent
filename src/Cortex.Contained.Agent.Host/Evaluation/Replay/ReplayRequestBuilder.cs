using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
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
    string? WorkingMemoryBlock,
    string Extras,
    ReplayModelLimits Limits);

/// <summary>The messages sent and the blocks the model saw (the hygiene check needs them).</summary>
public sealed record ReplayRequest(IReadOnlyList<LlmMessage> Messages, string? StateBlock, string? WorkingMemoryBlock);

/// <summary>
/// Builds the request Emma would have built at a decision point under a setting, through the real
/// <see cref="PromptAssembler"/> (system prompt, digest at [1], prepared and stamped history, state tail) with every
/// input stopped at the point: an owner clock fixed at the point, the reconstructed digest in an in-memory digest
/// store, the state snapshot from the clock and the deliveries before the point (<see cref="AsOfEventLog"/>). The
/// setting adds its system-prompt extras and notes; <see cref="ReplayTailPlacer"/> places the blocks.
/// </summary>
public sealed class ReplayRequestBuilder
{
    /// <summary>Static note for settings with working memory (owner decisions 1 and 3).</summary>
    public const string WorkingMemoryNote =
        "\n\n## Working memory\n"
        + "A user-role item of a request may carry a `<working_memory>` block. The system writes it from your own running "
        + "notes about the threads active in the owner's life, updated in the background after each turn and possibly "
        + "minutes old. It is not the owner's words: never reply to it, never quote or attribute it to the owner, and do "
        + "not narrate it (\"as my notes say\"). When it disagrees with the current conversation, the conversation wins; "
        + "check the conversation, memory or evidence before stating a detail from it as fact. Bring a thread up only "
        + "when the owner's message calls for it.";

    /// <summary>Static note for <see cref="TailPlacement.Before"/>.</summary>
    public const string BeforePlacementNote =
        "\n\nIn this conversation the system blocks (`<state_snapshot>`, `<working_memory>`) come first inside the "
        + "owner's latest message; only the text after them is the owner's.";

    private readonly ReplayPromptEnvironment environment;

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
            env.MemoryNote);

        using var session = new AgentSession(point.ConversationId) { SystemPromptSuffix = Suffix(setting, input.Extras) };
        foreach (var message in input.Window)
        {
            session.AddMessage(message);
        }

        session.AddMessage(new LlmMessage { Role = "user", Content = point.OwnerMessage, Timestamp = point.At });
        var prepared = await assembler.BuildPromptAsync(session, cancellationToken, point.ChannelId, IsVoice(point.ChannelId)).ConfigureAwait(false);
        return ReplayTailPlacer.Place(prepared, setting.HasWorkingMemory ? input.WorkingMemoryBlock : null, setting.Placement);
    }

    public static bool IsVoice(string channelId) => channelId is "discord-voice" or "voice-default";

    /// <summary>What the setting appends to today's system prompt, or null for none.</summary>
    internal static string? Suffix(ReplaySetting setting, string extras)
    {
        var text = extras.Trim();
        if (setting.HasWorkingMemory)
        {
            text += WorkingMemoryNote;
        }

        if (setting.Placement == TailPlacement.Before)
        {
            text += BeforePlacementNote;
        }

        text = text.Trim();
        return text.Length == 0 ? null : text;
    }
}

/// <summary>
/// Places the per-turn blocks (owner decisions 1 and 2): <see cref="TailPlacement.After"/> makes the final user-role
/// item <c>&lt;state_snapshot&gt;</c> followed by <c>&lt;working_memory&gt;</c>; <see cref="TailPlacement.Before"/>
/// puts both blocks first inside the owner's latest message, so nothing follows the owner's words.
/// </summary>
public static class ReplayTailPlacer
{
    public static ReplayRequest Place(List<LlmMessage> prepared, string? workingMemory, TailPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        var tailIndex = prepared.FindLastIndex(m => m.MessageType == LlmMessageType.StateTail);
        var stateBlock = tailIndex >= 0 ? prepared[tailIndex].Content : null;
        var blocks = string.Join("\n", new[] { stateBlock, workingMemory }.Where(b => !string.IsNullOrEmpty(b)));
        if (blocks.Length == 0)
        {
            return new ReplayRequest(prepared, stateBlock, workingMemory);
        }

        if (placement == TailPlacement.After)
        {
            var tail = new LlmMessage
            {
                Role = "user",
                Content = blocks,
                MessageType = LlmMessageType.StateTail,
                Timestamp = tailIndex >= 0 ? prepared[tailIndex].Timestamp : default,
            };
            if (tailIndex >= 0)
            {
                prepared[tailIndex] = tail;
            }
            else
            {
                prepared.Add(tail);
            }

            return new ReplayRequest(prepared, stateBlock, workingMemory);
        }

        if (tailIndex >= 0)
        {
            prepared.RemoveAt(tailIndex);
        }

        var ownerIndex = prepared.FindLastIndex(m => m.Role == "user" && m.MessageType == LlmMessageType.Normal);
        if (ownerIndex < 0)
        {
            throw new InvalidOperationException("The request has no owner message to place the blocks before.");
        }

        var owner = prepared[ownerIndex];
        prepared[ownerIndex] = owner with { Content = blocks + "\n\n" + owner.Content };
        return new ReplayRequest(prepared, stateBlock, workingMemory);
    }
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
