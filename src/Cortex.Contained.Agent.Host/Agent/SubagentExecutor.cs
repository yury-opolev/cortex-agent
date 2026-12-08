using System.Globalization;
using System.Text;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Builds a subagent worker's context (recalled memories, bootstrap context, skill) and drives the
/// <see cref="SubagentRunner"/> registered for the task, dispatching by the persisted
/// <see cref="SubagentTask.RunMode"/>. It returns the terminal <see cref="SubagentExecutionResult"/>
/// but never persists it — terminal persistence is owned exclusively by the
/// <see cref="SubagentExecutionCoordinator"/>.
/// </summary>
internal sealed class SubagentExecutor : ISubagentExecutor
{
    private readonly SubagentRunnerRegistry registry;
    private readonly IModelProvider modelProvider;
    private readonly string bootstrapContextPath;
    private readonly GoalMemoryRecall? memoryRecall;
    private readonly SkillRegistry? skillRegistry;
    private readonly SystemPromptStore? systemPromptStore;

    public SubagentExecutor(
        SubagentRunnerRegistry registry,
        ILlmClient llmClient,
        IModelProvider modelProvider,
        string stateRoot,
        ILogger<SubagentExecutor> logger,
        IMemoryService? memoryService = null,
        SkillRegistry? skillRegistry = null,
        SystemPromptStore? systemPromptStore = null)
    {
        this.registry = registry;
        this.modelProvider = modelProvider;
        this.bootstrapContextPath = Path.Combine(stateRoot, "context-bootstrap.md");
        this.memoryRecall = memoryService is null ? null : new GoalMemoryRecall(llmClient, modelProvider, memoryService, logger);
        this.skillRegistry = skillRegistry;
        this.systemPromptStore = systemPromptStore;
    }

    /// <inheritdoc />
    public async Task<SubagentExecutionResult> ExecuteAsync(
        SubagentTask task, CancellationToken cancellationToken)
    {
        // Use ONLY the runner the coordinator registered for this task, so a concurrent
        // sub_agent_send injecting into registry.TryGet(taskId) reaches the executing loop.
        // The coordinator always registers a runner before dispatching; a missing runner is
        // a programming error, surfaced as a Failed task by the coordinator's crash handler.
        var runner = this.registry.TryGet(task.TaskId)
            ?? throw new InvalidOperationException(
                $"No runner registered for task '{task.TaskId}' — register one before dispatching.");
        var model = this.modelProvider.DefaultModel;

        switch (task.RunMode)
        {
            case SubagentRunMode.New:
            {
                var memories = await this.RetrieveSubagentContextAsync(
                    task.Prompt, cancellationToken).ConfigureAwait(false);
                var bootstrapContext = this.LoadBootstrapContext();
                var systemPrompt = this.BuildSubagentSystemPrompt(memories, bootstrapContext, task.SkillName);

                return await runner.RunAsync(
                    model,
                    systemPrompt,
                    task.Prompt,
                    task.TaskId,
                    cancellationToken).ConfigureAwait(false);
            }

            case SubagentRunMode.Resume when task.Messages.Count > 0:
                return await runner.ResumeAsync(
                    model,
                    [.. task.Messages],
                    task.TaskId,
                    cancellationToken).ConfigureAwait(false);

            case SubagentRunMode.Resume:
                return new SubagentExecutionResult(
                    SubagentTaskState.Failed,
                    "Cannot resume a subagent without persisted messages.");

            default:
                throw new InvalidOperationException($"Unknown run mode {task.RunMode}.");
        }
    }

    /// <summary>
    /// Recalls the memories relevant to the subagent's task through the shared <see cref="GoalMemoryRecall"/>,
    /// rendered as one <c>- item</c> line each (empty when nothing was recalled).
    /// </summary>
    private async Task<string> RetrieveSubagentContextAsync(
        string taskPrompt, CancellationToken cancellationToken)
    {
        if (this.memoryRecall is null)
        {
            return string.Empty;
        }

        var memories = await this.memoryRecall.RecallAsync(taskPrompt, "subagent", cancellationToken).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (var m in memories)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {m.Content}");
        }

        return sb.ToString();
    }

    private string? LoadBootstrapContext()
    {
        try
        {
            if (File.Exists(this.bootstrapContextPath))
            {
                var content = File.ReadAllText(this.bootstrapContextPath).Trim();
                return content.Length > 0 ? content : null;
            }
        }
#pragma warning disable CA1031 // Bootstrap is optional context, never crash
        catch { /* ignore */ }
#pragma warning restore CA1031
        return null;
    }

    private string BuildSubagentSystemPrompt(string memories, string? bootstrapContext, string? skillName = null)
    {
        var config = this.systemPromptStore?.Read() ?? Cortex.Contained.Contracts.SystemPrompt.SystemPromptDefaults.Create();

        var skillValue = string.Empty;
        if (skillName is not null && this.skillRegistry is not null)
        {
            var skillContent = this.skillRegistry.ReadSkillContent(skillName);
            if (skillContent is not null)
            {
                skillValue = $"## Skill: {skillName}\n\n{skillContent}\n\n";
            }
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["personality"] = string.Empty,
            ["skill"] = skillValue,
            ["instructions"] = config.SubagentInstructions,
            ["skills"] = this.skillRegistry?.FormatForSystemPrompt() ?? string.Empty,
            ["coding_relay"] = config.CodingRelayAutonomous,
            ["bootstrap_context"] = string.IsNullOrWhiteSpace(bootstrapContext)
                ? string.Empty
                : $"\n## User context\n{bootstrapContext}",
            ["recalled_memories"] = string.IsNullOrWhiteSpace(memories)
                ? string.Empty
                : $"\n## Recalled context\n{memories}",
        };

        return SystemPromptRenderer.Render(config.SubagentTemplate, values);
    }
}
