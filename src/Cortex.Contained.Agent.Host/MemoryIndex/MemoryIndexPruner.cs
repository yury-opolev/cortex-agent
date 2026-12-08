using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>Keeps the stored memory index free of keywords that deleted or retitled memories supported (deterministic, no LLM).</summary>
public interface IMemoryIndexPruner
{
    /// <summary>
    /// Drops from the latest stored index every keyword no current title supports and every topic line left without keywords, and
    /// stores the result as a new version when it differs. Never throws (failures are logged); false when nothing was written.
    /// </summary>
    /// <param name="reason">A <see cref="MemoryIndexClearReasons"/> value (<c>memory_delete</c>, <c>memory_edit</c>); log only.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<bool> PruneAsync(string reason, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IMemoryIndexPruner"/> over the title source and the version store. Consolidation and compaction delete and
/// retitle memories during the day, so clearing the index each time would leave the agent without one; instead the keywords
/// whose words no current title contains (<see cref="MemoryIndexText.IsGrounded"/>, the validator's own rule) are removed and
/// every other line stays byte for byte. The version keeps its fingerprint, so the nightly step still sees that the
/// titles changed and rebuilds. Prunes are serialised; a version conflict (a clear or a nightly build got in between) is
/// dropped — the next night or the next prune catches up. Logs, counters and events carry counts and reasons only.
/// </summary>
public sealed partial class MemoryIndexPruner : IMemoryIndexPruner, IDisposable
{
    private readonly IMemoryIndexSource source;
    private readonly IMemoryIndexStore store;
    private readonly TimeProvider time;
    private readonly ILogger<MemoryIndexPruner> logger;
    private readonly ConsolidationMetrics? metrics;
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>Creates the pruner.</summary>
    public MemoryIndexPruner(IMemoryIndexSource source, IMemoryIndexStore store, TimeProvider time, ILogger<MemoryIndexPruner> logger, ConsolidationMetrics? metrics = null)
    {
        this.source = source;
        this.store = store;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>
    /// <paramref name="content"/> without the keywords no title in <paramref name="titles"/> supports; lines with all keywords
    /// supported are returned unchanged, a line left without keywords is dropped. Empty when nothing remains.
    /// </summary>
    public static string Prune(string content, IReadOnlyList<MemoryIndexTitle> titles)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(titles);
        var known = MemoryIndexText.TitleForms(titles);
        var kept = new List<string>();
        foreach (var line in content.ReplaceLineEndings("\n").Split('\n'))
        {
            if (!MemoryIndexText.IsTopicLine(line))
            {
                if (line.Trim().Length > 0)
                {
                    kept.Add(line);
                }

                continue;
            }

            // A number from a deleted title could survive in a topic name (names are exempt from keyword grounding).
            if (MemoryIndexText.HasUngroundedDigits(line, known))
            {
                continue;
            }

            var (topic, keywords) = MemoryIndexText.ParseLine(line);
            var supported = keywords.Where(k => MemoryIndexText.IsGrounded(k, known)).ToList();
            if (supported.Count == keywords.Count)
            {
                kept.Add(line);
            }
            else if (supported.Count > 0 && MemoryIndexText.HasGroundedWord(topic, known))
            {
                // Keywords were removed: keep the line only while its topic name still names something in the current titles.
                kept.Add($"- {topic}: {string.Join(", ", supported)}");
            }
        }

        return string.Join('\n', kept);
    }

    /// <inheritdoc />
    public async Task<bool> PruneAsync(string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var latest = await this.store.GetLatestMemoryIndexAsync(cancellationToken).ConfigureAwait(false);
            if (latest is null || latest.IsMarker || latest.Content.Length == 0)
            {
                return false;
            }

            var titles = await this.source.ListTitlesAsync(cancellationToken).ConfigureAwait(false);
            var pruned = Prune(latest.Content, titles);
            if (string.Equals(pruned, latest.Content, StringComparison.Ordinal))
            {
                return false;
            }

            var version = new MemoryIndexVersion(latest.Version + 1, pruned, latest.Fingerprint, titles.Count, this.time.GetUtcNow(), MemoryIndexSources.Prune);
            if (!await this.store.TryWriteMemoryIndexAsync(version, latest.Version, cancellationToken).ConfigureAwait(false))
            {
                this.LogConflict(reason, latest.Version);
                return false;
            }

            this.metrics?.MemoryIndex(MemoryIndexOutcomes.Pruned);
            var linesBefore = CountLines(latest.Content);
            var linesAfter = CountLines(pruned);
            this.LogPruned(reason, version.Version, linesBefore - linesAfter, linesAfter);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogFailed(reason, errorType);
            return false;
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    private static int CountLines(string content) => content.Length == 0 ? 0 : content.Split('\n').Length;

    [LoggerMessage(Level = LogLevel.Information, Message = "[memory-index] pruned after {Reason}: v{Version}, {Dropped} topic line(s) dropped, {Lines} left")]
    private partial void LogPruned(string reason, int version, int dropped, int lines);

    [LoggerMessage(Level = LogLevel.Information, Message = "[memory-index] prune after {Reason} dropped: v{Expected} changed meanwhile")]
    private partial void LogConflict(string reason, int expected);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[memory-index] prune after {Reason} failed: {ErrorType}; the next nightly build replaces the index")]
    private partial void LogFailed(string reason, string errorType);
}
