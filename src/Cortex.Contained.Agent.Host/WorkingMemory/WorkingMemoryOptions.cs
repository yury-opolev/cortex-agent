using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>
/// <c>Agent:WorkingMemory</c>: the working-memory experiment (Part A), the smaller verbatim window (Part B), the
/// 1-hour prompt cache and the tail placement. The owner's runtime switches are overlaid by <see cref="ExperimentSettings"/>.
/// </summary>
public sealed class WorkingMemoryOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:WorkingMemory";

    /// <summary>The owner's private channels by default.</summary>
    public const string DefaultPrivateChannels = "webchat-default|discord-dm|discord-voice|voice-default";

    /// <summary>A server channel other people read: never private, whatever the configuration says.</summary>
    public const string GuildChannel = "discord-guild";

    /// <summary>Part A: render and update working memory.</summary>
    public bool Enabled { get; set; }

    /// <summary>Part B: compact the conversation to <see cref="RecentWindowTokens"/> after each reply.</summary>
    public bool CompactWindow { get; set; }

    /// <summary>Threads rendered (3–12).</summary>
    public int MaxThreads { get; set; } = 7;

    /// <summary>A thread untouched this long is not rendered and is removed at the next update (1–72).</summary>
    public int ThreadTtlHours { get; set; } = 12;

    /// <summary>Malfunction guard on the reflector output length; never truncates.</summary>
    public int RunawayChars { get; set; } = 20_000;

    /// <summary>Reflector model; null = the memory model.</summary>
    public string? Model { get; set; }

    /// <summary><c>|</c>-separated private channel ids.</summary>
    public string PrivateChannels { get; set; } = DefaultPrivateChannels;

    /// <summary>Part B soft budget of the verbatim window, in estimated tokens.</summary>
    public int RecentWindowTokens { get; set; } = 16_000;

    /// <summary>Use Anthropic's 1-hour prompt cache instead of 5 minutes.</summary>
    public bool LongCacheTtl { get; set; }

    /// <summary>Where the tail goes in the final user turn.</summary>
    public TailPlacement TailPlacement { get; set; } = TailPlacement.After;

    /// <summary>Replay setting S1's large system prompt on private channels: every memory title by topic and the full skills.</summary>
    public bool RichSystemPrompt { get; set; }

    /// <summary>The private channel ids (trimmed, distinct, never <see cref="GuildChannel"/>).</summary>
    public IReadOnlyList<string> PrivateChannelIds =>
        [.. (this.PrivateChannels ?? string.Empty)
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => !string.Equals(id, GuildChannel, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)];

    /// <summary>True when working memory may be rendered in and updated from <paramref name="channelId"/>.</summary>
    public bool IsPrivateChannel(string? channelId) =>
        channelId is not null && this.PrivateChannelIds.Contains(channelId, StringComparer.Ordinal);

    /// <summary>A shallow copy.</summary>
    public WorkingMemoryOptions Copy() => (WorkingMemoryOptions)this.MemberwiseClone();

    /// <summary>Throws <see cref="InvalidOperationException"/> listing every <see cref="Validate"/> error (startup check).</summary>
    public void EnsureValid()
    {
        if (this.Validate() is { Count: > 0 } errors)
        {
            throw new InvalidOperationException("Invalid working memory configuration: " + string.Join(" ", errors));
        }
    }

    /// <summary>Validation errors (empty when valid).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (this.MaxThreads is < 3 or > 12)
        {
            errors.Add("maxThreads must be between 3 and 12.");
        }

        if (this.ThreadTtlHours is < 1 or > 72)
        {
            errors.Add("threadTtlHours must be between 1 and 72.");
        }

        if (this.RunawayChars is < 1_000 or > 1_000_000)
        {
            errors.Add("runawayChars must be between 1000 and 1000000.");
        }

        if (this.RecentWindowTokens is < 2_000 or > 200_000)
        {
            errors.Add("recentWindowTokens must be between 2000 and 200000.");
        }

        if (!Enum.IsDefined(this.TailPlacement))
        {
            errors.Add("tailPlacement must be after or before.");
        }

        return errors;
    }
}
