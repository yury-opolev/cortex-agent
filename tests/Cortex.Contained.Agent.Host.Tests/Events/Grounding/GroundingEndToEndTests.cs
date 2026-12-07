using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

/// <summary>The canonical case (spec §0): a scheduled task reads Fitbit data and sends a sleep summary.</summary>
public sealed class GroundingEndToEndTests : IAsyncDisposable, IAsyncLifetime
{
    private const string Fitbit = """{"sleep":[{"dateOfSleep":"2026-11-29","startTime":"2026-11-29T23:10:00.000","minutesAsleep":467,"timeInBed":503}]}""";
    private const string Summary = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";
    private static readonly RunProvenance Run = new("run_sleep", AuthorKinds.ScheduledTask, "t_42", "discord-dm", "scheduled task t_42 (\"sleep-chart\")");

    private readonly OutboxHarness h = new(withGrounding: true);
    private readonly ToolRegistry registry;
    private readonly ProactiveMessageDispatcher dispatcher;
    private readonly KnownSecrets secrets = new();

    public GroundingEndToEndTests()
    {
        this.secrets.Load(new LlmCredentials { Providers = [] });
        var capture = new EvidenceCapture(this.h.GroundingCache, () => this.h.GroundingOptions, NotifyZone, this.h.Time, NullLogger<EvidenceCapture>.Instance);
        var fitbit = Substitute.For<IAgentTool>();
        fitbit.Name.Returns("run_command");
        fitbit.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok(Fitbit));
        this.registry = new ToolRegistry(
            [fitbit],
            new ActiveChannelStore(),
            NullLogger<ToolRegistry>.Instance,
            eventRecorder: new ToolEventRecorder(this.h.Store, new ToolEventPayloads(this.secrets), NullLogger<ToolEventRecorder>.Instance, evidence: capture));
        this.dispatcher = new ProactiveMessageDispatcher(this.h.Outbox, NullLogger<ProactiveMessageDispatcher>.Instance);
    }

    private static TimeZoneInfo NotifyZone => TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task ScheduledSleepSummary_ReportGroundsTwoValuesAndFlagsTheScore()
    {
        var context = new ToolExecutionContext { ConversationId = "scheduled-t_42", ChannelId = "discord-dm", ToolCallId = "call_2", ToolRound = 1 };
        AgentToolResult tool;
        ProactiveDispatchResult sent;
        using (RunScope.Begin(Run))
        {
            tool = await this.registry.ExecuteAsync(new LlmToolCall { Id = "call_1", Name = "run_command", Arguments = "{\"command\":\"fbsync\"}" }, context, CancellationToken.None);
            sent = await this.dispatcher.DispatchAsync("discord-dm", Summary, context, CancellationToken.None);
        }

        var record = Assert.Single(context.ProactiveMessages.Collected);
        var report = await new DeliveryReportBuilder(this.h.Store, NullLogger<DeliveryReportBuilder>.Instance).BuildAsync(record, Run, CancellationToken.None);
        var rendered = DeliveryReportRenderer.Render(report);

        Assert.Contains($"grounded: \"7h47m\" ({tool.EvidenceId}), \"23:10\" ({tool.EvidenceId})", rendered, StringComparison.Ordinal);
        Assert.Contains("not found in that run's data: \"92%\" (unverified, not necessarily wrong)", rendered, StringComparison.Ordinal);
        Assert.Equal("Grounding: 2 found in this run's data; not found: \"92%\" (unverified — check before repeating).", sent.GroundingNote);
    }

    [Fact]
    public async Task ScheduledSleepSummary_EventsHoldNoValues_AndAPurgeLeavesNothingToResolve()
    {
        var context = new ToolExecutionContext { ConversationId = "scheduled-t_42", ChannelId = "discord-dm", ToolCallId = "call_2", ToolRound = 1 };
        using (RunScope.Begin(Run))
        {
            await this.registry.ExecuteAsync(new LlmToolCall { Id = "call_1", Name = "run_command", Arguments = "{}" }, context, CancellationToken.None);
            await this.dispatcher.DispatchAsync("discord-dm", Summary, context, CancellationToken.None);
        }

        var events = await this.h.Store.ListRunAsync(Run.RunId, CancellationToken.None);
        Assert.All(events, e => Assert.DoesNotContain("7h47m", e.Payload.ToJsonString(), StringComparison.Ordinal));
        Assert.All(events, e => Assert.DoesNotContain("minutesAsleep", e.Payload.ToJsonString(), StringComparison.Ordinal));
        var attempted = Assert.Single(events, e => e.Type == EventTypes.DeliveryAttempted);
        var rowId = (long)attempted.Payload["messageRowId"]!;

        await this.h.Store.DeleteChannelMessagesAsync("discord-dm");

        Assert.Null(await this.h.Store.GetOutboxPayloadTextAsync(rowId, CancellationToken.None));
        Assert.DoesNotContain(await this.h.Store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All), m => m.Content.Contains("7h47m", StringComparison.Ordinal));
    }
}
