using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>
/// The cached rich system prompt section. It is built on first use and then served byte for byte until
/// <see cref="RichPromptGeneration"/> moves on, so the prompt cache survives between refreshes; memories added during the
/// day appear after the next refresh (the replay's "as of the session start"). A stale snapshot is never served: a build
/// that an invalidation overtook is discarded and redone (up to <see cref="MaxAttempts"/> times), and a failed build
/// returns null so the caller falls back to today's prompt. Builds are serialised. Logs carry counts, sizes and a short
/// hash only.
/// </summary>
public sealed partial class RichPromptSnapshot : IDisposable
{
    /// <summary>Builds tried in one call while invalidations keep arriving.</summary>
    internal const int MaxAttempts = 3;

    private readonly IRichPromptSource source;
    private readonly RichPromptGeneration generation;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<RichPromptSnapshot> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private Entry? cached;

    /// <summary>Creates the snapshot; <paramref name="zone"/> dates the titles section (the owner's local date).</summary>
    public RichPromptSnapshot(IRichPromptSource source, RichPromptGeneration generation, TimeProvider time, TimeZoneInfo zone, ILogger<RichPromptSnapshot> logger)
    {
        this.source = source;
        this.generation = generation;
        this.time = time;
        this.zone = zone;
        this.logger = logger;
    }

    /// <summary>The snapshot of the current generation (built when missing or stale), or null when it could not be built.</summary>
    public async Task<RichPromptContent?> GetAsync(CancellationToken cancellationToken)
    {
        if (this.Fresh() is { } fresh)
        {
            return fresh;
        }

        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var expected = this.generation.Current;
                if (Volatile.Read(ref this.cached) is { } entry && entry.Generation == expected)
                {
                    return entry.Content;
                }

                var started = this.time.GetTimestamp();
                var content = await this.BuildAsync(vetPending: attempt == 0, cancellationToken).ConfigureAwait(false);
                if (this.generation.Current != expected)
                {
                    // Invalidated during the build: the result may still hold a title that was just deleted.
                    continue;
                }

                Volatile.Write(ref this.cached, new Entry(expected, content));
                var elapsedMs = (long)this.time.GetElapsedTime(started).TotalMilliseconds;
                var chars = content.Titles.Length + content.Skills.Length;
                var hash = Hash(content);
                this.LogBuilt(expected, content.Memories, content.Topics, content.SkillCount, chars, hash, elapsedMs);
                return content;
            }

            this.LogUnsettled(MaxAttempts);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogBuildFailed(errorType);
            return null;
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    private RichPromptContent? Fresh() =>
        Volatile.Read(ref this.cached) is { } entry && entry.Generation == this.generation.Current ? entry.Content : null;

    private async Task<RichPromptContent> BuildAsync(bool vetPending, CancellationToken cancellationToken)
    {
        var memories = await this.source.ListMemoriesAsync(cancellationToken).ConfigureAwait(false);
        var skills = await this.source.ListSkillsAsync(vetPending, cancellationToken).ConfigureAwait(false);
        var asOf = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(this.time.GetUtcNow(), this.zone).DateTime);
        return new RichPromptContent(
            RichPromptRenderer.RenderTitles(memories, asOf),
            RichPromptRenderer.RenderSkills(skills),
            memories.Count,
            memories.Select(m => m.Topic).Distinct(StringComparer.Ordinal).Count(),
            skills.Count);
    }

    private static string Hash(RichPromptContent content) => EventHashing.Sha256Hex(content.Titles + "\u001E" + content.Skills)[..12];

    private sealed record Entry(long Generation, RichPromptContent Content);

    [LoggerMessage(Level = LogLevel.Information, Message = "[rich-prompt] snapshot g{Generation} built: {Memories} memories, {Topics} topics, {Skills} skills, {Chars} chars, sha256 {Hash}, {ElapsedMs} ms")]
    private partial void LogBuilt(long generation, int memories, int topics, int skills, int chars, string hash, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[rich-prompt] snapshot invalidated during {Attempts} builds in a row; today's prompt is used for this turn")]
    private partial void LogUnsettled(int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[rich-prompt] snapshot build failed: {ErrorType}; today's prompt is used for this turn")]
    private partial void LogBuildFailed(string errorType);
}
