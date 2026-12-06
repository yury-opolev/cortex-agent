using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayGeneratorTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly ReplayConfiguration Configuration = ReplayMatrix.Configuration(new ReplayOptions(), "S1@claude-opus-5.5");
    private static readonly ReplayRequest Request = new([new() { Role = "system", Content = "sys" }, new() { Role = "user", Content = "next?" }], "<state_snapshot/>", "<working_memory/>");
    private static readonly IReadOnlyList<LlmToolDefinition> Tools = [new() { Name = "start_timer", ParametersSchema = "{}" }];

    private readonly FakeTimeProvider time = new(At);
    private readonly List<TimeSpan> delays = [];
    private readonly ScriptedLlm llm = new();

    private static DecisionPoint Point(bool afterPause = false) => new("p0001", "s", ReplaySessionTypes.Gym, "discord-voice-default", "discord-voice", 1, At, afterPause, "next?", null, null, string.Empty);

    private ReplayGenerator Generator() => new(this.llm, new ReplayCostMeter(new ReplayOptions(), 100, 0), this.time, 3, 0.7, (d, _) =>
    {
        this.delays.Add(d);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task GenerateAsync_RecordsTextAndToolCallsWithoutExecuting_AndMeasuresTheCall()
    {
        this.llm.BeforeChunk = () => this.time.Advance(TimeSpan.FromMilliseconds(100));
        this.llm.Stream = _ =>
        [
            new() { ContentDelta = "Rest " },
            new() { ToolCallDeltas = [new() { Index = 0, Id = "c1", Name = "start_timer", ArgumentsDelta = "{\"seconds\":" }] },
            new() { ToolCallDeltas = [new() { Index = 0, ArgumentsDelta = "90}" }] },
            new() { ContentDelta = "timer set" },
            new() { IsComplete = true, Usage = new LlmTokenUsage { PromptTokens = 100, CacheReadTokens = 900, CompletionTokens = 50 } },
        ];

        var generation = await this.Generator().GenerateAsync(Point(), Configuration, Request, Tools, 4096, CancellationToken.None);

        Assert.Equal("Rest timer set", generation.Text);
        Assert.Equal([new ReplayToolCall("start_timer", "{\"seconds\":90}")], generation.ToolCalls);
        var sent = Assert.Single(this.llm.Streamed);
        Assert.True(sent.PinnedProvider);
        Assert.Null(sent.ReasoningEffort);
        Assert.Same(Tools, sent.Tools);
        Assert.Equal((100d, 500d), (generation.TtftMs!.Value, generation.TotalMs));
        Assert.Equal((100, 900, 50), (generation.PromptTokens, generation.CacheReadTokens, generation.OutputTokens));
        Assert.Equal(((100 * 5) + (900 * 5 * 0.1) + (50 * 25)) / 1_000_000d, generation.CostUsd, 12);
        Assert.Equal(("<state_snapshot/>", "<working_memory/>"), (generation.StateBlock, generation.WorkingMemoryBlock));
    }

    [Fact]
    public async Task GenerateAsync_TransientError_RetriesWithBackoff()
    {
        var calls = 0;
        this.llm.Stream = _ => calls++ == 0
            ? [new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body text" }]
            : [new LlmStreamChunk { ContentDelta = "ok" }, new LlmStreamChunk { IsComplete = true }];

        var generation = await this.Generator().GenerateAsync(Point(), Configuration, Request, Tools, 4096, CancellationToken.None);

        Assert.Null(generation.Error);
        Assert.Equal(2, this.llm.Streamed.Count);
        Assert.Equal([TimeSpan.FromSeconds(2)], this.delays);
    }

    [Fact]
    public async Task GenerateAsync_EveryAttemptFails_KeepsOnlyTheStatusLabel()
    {
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body text" }];

        var generation = await this.Generator().GenerateAsync(Point(), Configuration, Request, Tools, 4096, CancellationToken.None);

        Assert.Equal("HTTP 529", generation.Error);
        Assert.Null(generation.Text);
        Assert.Equal(3, this.llm.Streamed.Count);
    }

    [Fact]
    public async Task GenerateAsync_FirstReplyAfterAPause_MissesThePromptCache()
    {
        await this.Generator().GenerateAsync(Point(afterPause: true), Configuration, Request, Tools, 4096, CancellationToken.None);

        Assert.StartsWith("[replay p0001]\nsys", this.llm.Streamed.Single().Messages[0].Content, StringComparison.Ordinal);
    }
}
