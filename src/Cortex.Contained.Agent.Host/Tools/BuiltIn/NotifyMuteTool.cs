using System.Globalization;
using System.Text.Json;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary>
/// <c>notify_mute</c> (spec §2.8–2.9, §5): turns "don't notify me about this" into an enforced mute rule. Only while
/// answering a directed owner message in a main-agent run (never from scheduled tasks, timers or subagents). The model
/// names the delivery; the rule key is derived from its recorded provenance.
/// </summary>
internal sealed class NotifyMuteTool : IAgentTool
{
    private const string ProducerPrefix = "producer:";

    private readonly NotifyMuteService mutes;
    private readonly NotifyRefResolver resolver;
    private readonly Func<string, string?> taskDescription;
    private readonly TimeZoneInfo zone;

    public NotifyMuteTool(NotifyMuteService mutes, NotifyRefResolver resolver, Func<string, string?> taskDescription, TimeZoneInfo zone)
    {
        this.mutes = mutes;
        this.resolver = resolver;
        this.taskDescription = taskDescription;
        this.zone = zone;
    }

    /// <inheritdoc />
    public string Name => "notify_mute";

    /// <inheritdoc />
    public string Description =>
        "Mute future notifications the owner does not want (\"don't notify me about this\"). Name the delivery they mean "
        + "(its ev_… id from the deliveries list of the state snapshot; op_…, ob_… or a queued nq_… id also work) and a scope: "
        + "task (that scheduled task), producer (that subagent, or all session timers) or topic (1-3 keywords that must all appear). "
        + "The task keeps running; only its notifications are dropped. Only while answering the owner's own message.";

    /// <inheritdoc />
    public string ParametersSchema => """
        {"type":"object","properties":{
          "deliveryRef":{"type":"string","description":"The delivery the owner means (ev_…, op_…, ob_… or nq_…). Required for scope task or producer."},
          "scope":{"type":"string","enum":["task","producer","topic"]},
          "keywords":{"type":"array","items":{"type":"string"},"maxItems":3,"description":"Scope topic: 1-3 single words that must all appear in a message."},
          "duration":{"type":"string","enum":["today","week","forever"]}
        },"required":["scope"]}
        """;

    /// <summary>True only for a directed owner message handled by the main agent.</summary>
    internal static bool IsOwnerTurn(ToolExecutionContext context) =>
        RunScope.Current is { AuthorKind: AuthorKinds.Main } && context.Reply.Directed;

    /// <summary>The owner's request row, when known.</summary>
    internal static long? SourceRow(ToolExecutionContext context) =>
        context.Reply.UserMessageRowId > 0 ? context.Reply.UserMessageRowId : RunScope.Current?.UserMessageRowId;

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsOwnerTurn(context))
        {
            return AgentToolResult.Fail("notify_mute only works while answering the owner's own message.");
        }

        string? scope;
        string? reference;
        string? duration;
        var keywords = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            scope = Text(root, "scope");
            reference = Text(root, "deliveryRef");
            duration = Text(root, "duration");
            if (root.TryGetProperty("keywords", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                keywords.AddRange(array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            }
        }
        catch (JsonException ex)
        {
            return AgentToolResult.Fail($"Invalid JSON arguments: {ex.Message}");
        }

        if (!MuteDurations.IsValid(duration))
        {
            return AgentToolResult.Fail("duration must be today, week or forever.");
        }

        MuteRequest request;
        if (scope == MuteKeyTypes.Topic)
        {
            if (MuteMatcher.NormalizeKeywords(keywords, out var error) is not { } words)
            {
                return AgentToolResult.Fail(error!);
            }

            request = new MuteRequest(MuteKeyTypes.Topic, MuteMatcher.TopicValue(words), null, MuteCreators.Chat, SourceRow(context), duration);
        }
        else if (scope is MuteKeyTypes.Task or MuteKeyTypes.Producer)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return AgentToolResult.Fail("deliveryRef is required for scope task or producer.");
            }

            var producer = await this.resolver.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
            if (producer is null)
            {
                return AgentToolResult.Fail($"Unknown delivery reference '{reference}'.");
            }

            if (scope == MuteKeyTypes.Task)
            {
                if (producer.TaskId is null)
                {
                    return AgentToolResult.Fail("That delivery did not come from a scheduled task; use scope producer or topic.");
                }

                request = new MuteRequest(MuteKeyTypes.Task, producer.TaskId, this.taskDescription(producer.TaskId) ?? producer.Label, MuteCreators.Chat, SourceRow(context), duration);
            }
            else
            {
                if (producer.TaskId is not null)
                {
                    return AgentToolResult.Fail("That delivery came from a scheduled task; use scope task.");
                }

                if (producer.Key == NotifyProducer.MainKey || !producer.Key.StartsWith(ProducerPrefix, StringComparison.Ordinal))
                {
                    return AgentToolResult.Fail("That message came from you (or a digest), not from a subagent or timer; a message from the main agent has no producer to mute; mute a topic instead.");
                }

                request = new MuteRequest(MuteKeyTypes.Producer, producer.Key[ProducerPrefix.Length..], producer.Label, MuteCreators.Chat, SourceRow(context), duration);
            }
        }
        else
        {
            return AgentToolResult.Fail("scope must be task, producer or topic.");
        }

        MuteRule rule;
        try
        {
            rule = await this.mutes.AddAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return AgentToolResult.Fail(ex.Message);
        }

        return AgentToolResult.Ok(this.Describe(rule));
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private string Describe(MuteRule rule)
    {
        var until = rule.ExpiresAt is { } expires
            ? " until " + TimeZoneInfo.ConvertTime(expires, this.zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : string.Empty;
        return rule.KeyType switch
        {
            MuteKeyTypes.Task => $"Muted task \"{rule.Label ?? rule.KeyValue}\" ({rule.Id}){until}. The task still runs; delete it with schedule_task if it only sends this.",
            MuteKeyTypes.Topic => $"Muted notifications about \"{rule.KeyValue}\" ({rule.Id}){until}.",
            _ => $"Muted notifications from {rule.Label ?? rule.KeyValue} ({rule.Id}){until}.",
        };
    }
}
