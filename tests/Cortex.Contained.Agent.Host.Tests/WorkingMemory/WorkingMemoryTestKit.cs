using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

/// <summary>Fixed clock (Sunday 29 November 2026, 14:40 Paris) and builders for working-memory tests.</summary>
internal static class WorkingMemoryTestKit
{
    public static readonly DateTimeOffset Now = StateTestKit.Now;

    public static readonly TimeZoneInfo Paris = StateTestKit.Paris;

    public static WorkingMemoryThread MindThread(
        string id,
        string title = "Gym session",
        string state = "Day B",
        TimeSpan? touchedAgo = null,
        TimeSpan? startedAgo = null,
        string[]? channels = null,
        string[]? refs = null,
        string[]? ownerRefs = null)
    {
        var touched = touchedAgo ?? TimeSpan.FromMinutes(2);
        return new WorkingMemoryThread
        {
            Id = id,
            Title = title,
            State = state,
            Channels = channels ?? ["discord-voice"],
            StartedAt = Now - (startedAgo ?? touched),
            TouchedAt = Now - touched,
            Refs = refs ?? ["msg:1"],
            OwnerRefs = ownerRefs ?? refs ?? ["msg:1"],
        };
    }

    public static WorkingMemoryExchange Owner(long id, string text, string channel = "discord-dm", TimeSpan? ago = null) =>
        new(MemorySources.Message(id), WorkingMemoryExchangeKind.Owner, channel, Now - (ago ?? TimeSpan.FromMinutes(1)), text);

    public static WorkingMemoryExchange Assistant(long id, string text, string channel = "discord-dm", TimeSpan? ago = null) =>
        new(MemorySources.Message(id), WorkingMemoryExchangeKind.Assistant, channel, Now - (ago ?? TimeSpan.FromMinutes(1)), text);

    public static WorkingMemoryOptions MindOptions(Action<WorkingMemoryOptions>? configure = null)
    {
        var options = new WorkingMemoryOptions { Enabled = true };
        configure?.Invoke(options);
        return options;
    }
}
