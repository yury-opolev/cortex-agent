using System.Text;
using System.Text.Json;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>A memory recalled for a goal: its text and when it was last updated (null when unknown).</summary>
public sealed record RecalledMemory(string Content, DateTimeOffset? UpdatedAt);

/// <summary>Recalls the long-term memories relevant to a goal (a subagent's task, a scheduled task's run).</summary>
public interface IGoalMemoryRecall
{
    /// <summary>
    /// The memories relevant to <paramref name="goal"/>, best first; empty when nothing fits or recall fails (never throws).
    /// <paramref name="purpose"/> labels the two LLM calls (<c>{purpose}-context-query</c>, <c>{purpose}-context-filter</c>).
    /// </summary>
    Task<IReadOnlyList<RecalledMemory>> RecallAsync(string goal, string purpose, CancellationToken cancellationToken);
}

/// <summary>
/// Goal-picked memory recall shared by subagents and scheduled tasks: an LLM writes 3–5 search queries for the goal,
/// each runs a dense similarity lookup (<see cref="IMemoryService.FindSimilarAsync(string, int, float, CancellationToken)"/>,
/// top 3, cosine ≥ <see cref="MinMemoryScore"/>), the best <see cref="MaxMemoryResults"/> distinct candidates go to an LLM
/// relevance filter, and the kept items are returned. A failed or unparsable filter keeps every candidate. Logs carry counts only.
/// </summary>
internal sealed partial class GoalMemoryRecall : IGoalMemoryRecall
{
    /// <summary>Maximum memories returned.</summary>
    internal const int MaxMemoryResults = 6;

    /// <summary>Minimum cosine similarity of a candidate.</summary>
    internal const float MinMemoryScore = 0.3f;

    private readonly ILlmClient llmClient;
    private readonly IModelProvider modelProvider;
    private readonly IMemoryService memoryService;
    private readonly ILogger logger;

    public GoalMemoryRecall(ILlmClient llmClient, IModelProvider modelProvider, IMemoryService memoryService, ILogger logger)
    {
        this.llmClient = llmClient;
        this.modelProvider = modelProvider;
        this.memoryService = memoryService;
        this.logger = logger;
    }

    private const string ContextQueryPrompt = """
        You are preparing context for a worker who will execute a task autonomously. The worker has
        access to tools (bash, python, file operations, memory search) but starts with NO context
        about the user, project, or environment. Your job is to generate precise search queries
        that will retrieve the most useful context from the assistant's long-term memory.

        Think carefully about what the worker needs to succeed. Cover both:

        **Facts, configurations, and preferences:**
        - Who is the user? What are their preferences for this type of work?
        - What project/codebase/environment is this task about?
        - Are there specific tools, APIs, accounts, or configurations already set up?
        - Has the user expressed preferences about HOW this kind of work should be done?
        - Are there related past decisions or constraints the worker should respect?

        **Techniques, approaches, and lessons learned:**
        - Has a similar task been done before? What approach worked?
        - Are there known pitfalls, workarounds, or best practices for this type of work?
        - What problem-solving strategies or workflows apply here?

        Write each query as a natural phrase (5-20 words) that would match relevant memory content
        via semantic similarity. Be specific — "user's email notification preferences" is better
        than "email settings". Think about what you'd want to know if YOU were about to do this task
        with no prior context.

        Generate 3-5 queries total covering both categories. If the task is trivial and unlikely
        to benefit from context, return an empty array.

        Respond with exactly one JSON object:
        {"queries": ["...", "...", "..."]}
        """;

    private const string FilterPrompt = """
        You are selecting context for a worker who will execute a task autonomously.
        The worker starts with no knowledge about the user, project, or environment.

        For each candidate, ask: "Could this help the worker do a better job?"
        When in doubt, include it — some context is better than none.

        Drop items that are:
        - Clearly about a completely unrelated topic
        - Duplicating information already present in another item
        - Too generic to be useful (e.g., "write clean code")

        Keep items that:
        - Tell something about the user (preferences, habits, who they are)
        - Provide actionable context (tool configs, API keys, established patterns)
        - Contain techniques or lessons learned from similar past work
        - Name specific files, services, or conventions relevant to the task

        Respond with JSON:
        {
          "relevant_memories": ["exact text of each relevant memory item"]
        }

        Preserve the exact text of kept items. Return an empty array only if nothing is relevant.
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecalledMemory>> RecallAsync(string goal, string purpose, CancellationToken cancellationToken)
    {
        try
        {
            var queries = await this.GenerateQueriesAsync(goal, purpose, cancellationToken).ConfigureAwait(false);
            var candidates = await this.SearchMemoriesAsync(queries, MaxMemoryResults, MinMemoryScore, cancellationToken).ConfigureAwait(false);
            if (candidates.Count == 0)
            {
                return [];
            }

            this.LogCandidates(purpose, candidates.Count);
            var kept = await this.FilterAsync(goal, purpose, candidates, cancellationToken).ConfigureAwait(false);
            if (kept.Count > 0)
            {
                this.LogRecalled(purpose, kept.Count);
            }

            return kept;
        }
#pragma warning disable CA1031 // Recall is optional context: it must never stop the work it serves.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogRecallFailed(purpose, ex.GetType().Name);
            return [];
        }
    }

    /// <summary>Runs the queries as dense lookups, de-duplicated by content, best <paramref name="maxResults"/> first.</summary>
    internal async Task<List<SearchResult>> SearchMemoriesAsync(
        List<string> queries, int maxResults, float minScore, CancellationToken cancellationToken)
    {
        if (queries.Count == 0)
        {
            return [];
        }

        var allResults = new Dictionary<string, SearchResult>(StringComparer.Ordinal);
        foreach (var query in queries)
        {
            var results = await this.memoryService.FindSimilarAsync(query, 3, minScore, cancellationToken).ConfigureAwait(false);
            foreach (var r in results)
            {
                allResults.TryAdd(r.Content ?? string.Empty, r);
            }
        }

        return [.. allResults.Values.OrderByDescending(r => r.Score).Take(maxResults)];
    }

    private async Task<List<string>> GenerateQueriesAsync(string goal, string purpose, CancellationToken cancellationToken)
    {
        var request = new LlmCompletionRequest
        {
            Model = this.modelProvider.DefaultModel,
            Messages =
            [
                new LlmMessage { Role = "system", Content = ContextQueryPrompt },
                new LlmMessage { Role = "user", Content = $"Task:\n{goal}" },
            ],
            Temperature = 0.0,
            MaxTokens = TokenLimits.ResolveMaxOutput(this.modelProvider),
            RequestId = Guid.NewGuid().ToString("N"),
            ConversationId = $"{purpose}-context-query",
        };

        var result = await this.llmClient.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
        {
            this.LogQueryGenerationFailed(purpose);
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(Memory.MemoryConsolidationService.StripToJson(result.Content));
            var queries = doc.RootElement.TryGetProperty("queries", out var q)
                ? q.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList()
                : [];
            this.LogQueriesGenerated(purpose, queries.Count);
            return queries;
        }
#pragma warning disable CA1031 // Malformed LLM output means no queries, not a failure.
        catch (Exception)
#pragma warning restore CA1031
        {
            this.LogQueryParseFailed(purpose);
            return [];
        }
    }

    private async Task<List<RecalledMemory>> FilterAsync(
        string goal, string purpose, List<SearchResult> candidates, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Task: {goal}");
        sb.AppendLine();
        sb.AppendLine("Memory candidates:");
        foreach (var r in candidates)
        {
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"- {r.Content}");
        }

        var request = new LlmCompletionRequest
        {
            Model = this.modelProvider.DefaultModel,
            Messages =
            [
                new LlmMessage { Role = "system", Content = FilterPrompt },
                new LlmMessage { Role = "user", Content = sb.ToString() },
            ],
            Temperature = 0.0,
            MaxTokens = TokenLimits.ResolveMaxOutput(this.modelProvider),
            RequestId = Guid.NewGuid().ToString("N"),
            ConversationId = $"{purpose}-context-filter",
        };

        var all = candidates.Select(ToRecalled).ToList();
        var result = await this.llmClient.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
        {
            // Noisy context is better than none.
            this.LogFilterFailed(purpose);
            return all;
        }

        try
        {
            using var doc = JsonDocument.Parse(Memory.MemoryConsolidationService.StripToJson(result.Content));
            var keptTexts = doc.RootElement.TryGetProperty("relevant_memories", out var rm)
                ? rm.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList()
                : [];
            this.LogFiltered(purpose, candidates.Count, keptTexts.Count);

            // The filter returns texts; a text it reproduced exactly keeps its candidate's date.
            var byContent = all.GroupBy(m => m.Content, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            return [.. keptTexts.Select(t => byContent.TryGetValue(t, out var m) ? m : new RecalledMemory(t, null))];
        }
#pragma warning disable CA1031 // Malformed LLM output: keep every candidate.
        catch (Exception)
#pragma warning restore CA1031
        {
            this.LogFilterParseFailed(purpose);
            return all;
        }
    }

    private static RecalledMemory ToRecalled(SearchResult r) =>
        new(r.Content ?? string.Empty, r.UpdatedAt == default ? null : r.UpdatedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "[goal-recall] {Purpose}: {Count} queries generated")]
    private partial void LogQueriesGenerated(string purpose, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[goal-recall] {Purpose}: query generation failed")]
    private partial void LogQueryGenerationFailed(string purpose);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[goal-recall] {Purpose}: query parse failed")]
    private partial void LogQueryParseFailed(string purpose);

    [LoggerMessage(Level = LogLevel.Information, Message = "[goal-recall] {Purpose}: {Count} memory candidates")]
    private partial void LogCandidates(string purpose, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "[goal-recall] {Purpose}: filtered {Candidates}->{Kept} memories")]
    private partial void LogFiltered(string purpose, int candidates, int kept);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[goal-recall] {Purpose}: relevance filter failed, keeping all candidates")]
    private partial void LogFilterFailed(string purpose);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[goal-recall] {Purpose}: relevance filter parse failed, keeping all candidates")]
    private partial void LogFilterParseFailed(string purpose);

    [LoggerMessage(Level = LogLevel.Information, Message = "[goal-recall] {Purpose}: recalled {Count} memories")]
    private partial void LogRecalled(string purpose, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[goal-recall] {Purpose}: recall failed ({ErrorType})")]
    private partial void LogRecallFailed(string purpose, string errorType);
}
