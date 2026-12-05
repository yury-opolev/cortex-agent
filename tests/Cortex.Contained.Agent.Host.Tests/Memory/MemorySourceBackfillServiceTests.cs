using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class MemorySourceBackfillServiceTests : IDisposable
{
    private static readonly DateTimeOffset Created = new(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly IMemoryCreationTimes times = Substitute.For<IMemoryCreationTimes>();
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();
    private readonly IMemorySourceMatcher matcher = Substitute.For<IMemorySourceMatcher>();
    private readonly MemoryConsolidationService consolidation;
    private readonly Dictionary<string, List<string>> sources = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource shutdown = new();
    private readonly CapturingLogger<MemorySourceBackfillService> log = new();
    private readonly MemorySourceBackfillService sut;

    public MemorySourceBackfillServiceTests()
    {
        this.consolidation = new MemoryConsolidationService(Substitute.For<ILlmClient>(), this.memories, NullLogger<MemoryConsolidationService>.Instance);
        this.times.ListCreationTimesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => this.sources.Select(kv => new MemoryCreationTime(kv.Key, Created, kv.Value.ToList())).ToList());
        this.memories.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => new MemoryResult
        {
            MemoryId = call.Arg<string>(),
            Title = "Invented title",
            Content = "Invented content of " + call.Arg<string>(),
            Sources = this.sources[call.Arg<string>()].ToList(),
            CreatedAt = Created,
        });
        this.memories.AddSourcesAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                this.sources[call.ArgAt<string>(0)] = [.. MemorySources.Merge(this.sources[call.ArgAt<string>(0)], call.ArgAt<IReadOnlyCollection<string>>(1))];
                return true;
            });
        this.sut = new MemorySourceBackfillService(this.times, this.memories, this.matcher, this.consolidation, TimeProvider.System, this.log, this.shutdown.Token);
    }

    public void Dispose()
    {
        this.shutdown.Dispose();
        this.consolidation.Dispose();
    }

    private async Task<MemorySourceBackfillStatus> WaitForAsync(MemorySourceBackfillState state)
    {
        for (var i = 0; i < 1000; i++)
        {
            var status = this.sut.GetStatus();
            if (status.State == state)
            {
                return status;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"State {state} not reached.");
    }

    // The final state is published just before the final log line is written.
    private async Task WaitForLogAsync(string fragment)
    {
        for (var i = 0; i < 1000; i++)
        {
            if (this.log.Messages.Any(m => m.Contains(fragment, StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"Log containing '{fragment}' not written.");
    }

    [Fact]
    public void GetStatus_NeverStarted_IsIdle()
    {
        var status = this.sut.GetStatus();

        Assert.Equal(MemorySourceBackfillState.Idle, status.State);
        Assert.Null(status.StartedAt);
    }

    [Fact]
    public async Task Start_WorkInFlight_ReturnsRunningImmediatelyAndReportsProgress()
    {
        this.sources["m1"] = [];
        this.sources["m2"] = [];
        this.sources["m3"] = [];
        var gate = new TaskCompletionSource<MemorySourceMatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.matcher.FindAsync(Arg.Is<string>(q => q.EndsWith("m2", StringComparison.Ordinal)), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(_ => gate.Task);
        this.matcher.FindAsync(Arg.Is<string>(q => !q.EndsWith("m2", StringComparison.Ordinal)), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.9));

        var started = this.sut.Start();

        Assert.Equal(MemorySourceBackfillState.Running, started.State);
        Assert.NotNull(started.StartedAt);
        for (var i = 0; i < 1000 && this.sut.GetStatus().Checked < 1; i++)
        {
            await Task.Delay(10);
        }

        var mid = this.sut.GetStatus();
        Assert.Equal(MemorySourceBackfillState.Running, mid.State);
        Assert.Equal(3, mid.Total);
        Assert.Equal(1, mid.Checked);
        Assert.Equal(1, mid.Matched);
        gate.SetResult(null);
        var done = await this.WaitForAsync(MemorySourceBackfillState.Completed);
        Assert.Equal(3, done.Checked);
        Assert.Equal(2, done.Matched);
        Assert.NotNull(done.FinishedAt);
        Assert.Null(done.Error);
    }

    [Fact]
    public async Task Start_WhileRunning_ReturnsCurrentStatusWithoutSecondJob()
    {
        this.sources["m1"] = [];
        var gate = new TaskCompletionSource<MemorySourceMatch?>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(_ => gate.Task);
        var first = this.sut.Start();

        var second = this.sut.Start();

        Assert.Equal(MemorySourceBackfillState.Running, second.State);
        Assert.Equal(first.StartedAt, second.StartedAt);
        gate.SetResult(null);
        await this.WaitForAsync(MemorySourceBackfillState.Completed);
        await this.matcher.Received(1).FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_AfterCompletion_RunsAgain()
    {
        this.sources["m1"] = [];
        this.sut.Start();
        await this.WaitForAsync(MemorySourceBackfillState.Completed);

        var again = this.sut.Start();

        Assert.Equal(MemorySourceBackfillState.Running, again.State);
        await this.WaitForAsync(MemorySourceBackfillState.Completed);
    }

    [Fact]
    public async Task Start_ShutdownWhileRunning_EndsFailedAsCancelled()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return null;
            });
        this.sut.Start();

        await this.shutdown.CancelAsync();

        var status = await this.WaitForAsync(MemorySourceBackfillState.Failed);
        Assert.Equal(MemorySourceBackfillStatus.CancelledError, status.Error);
        Assert.NotNull(status.FinishedAt);
    }

    [Fact]
    public async Task Start_MatcherThrows_EndsFailedWithExceptionTypeOnlyAndLogsNoContent()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<MemorySourceMatch?>(_ => throw new InvalidOperationException("Invented content of m1"));

        this.sut.Start();

        var status = await this.WaitForAsync(MemorySourceBackfillState.Failed);
        Assert.Equal(nameof(InvalidOperationException), status.Error);
        await this.WaitForLogAsync("Memory source backfill failed");
        Assert.All(this.log.Messages, m => Assert.DoesNotContain("Invented", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Start_Completed_LogsCountsOnly()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.9));

        this.sut.Start();
        await this.WaitForAsync(MemorySourceBackfillState.Completed);
        await this.WaitForLogAsync("scanned 1 memories");

        Assert.Contains(this.log.Messages, m => m.Contains("scanned 1 memories", StringComparison.Ordinal) && m.Contains("inferred 1", StringComparison.Ordinal));
        Assert.All(this.log.Messages, m => Assert.DoesNotContain("Invented", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_MatchAboveThreshold_StoresInferredSource()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.8));

        var report = await this.sut.RunAsync(CancellationToken.None);

        Assert.Equal(["inferred:msg:42"], this.sources["m1"]);
        Assert.Equal(1, report.Scanned);
        Assert.Equal(1, report.Matched);
        await this.matcher.Received(1).FindAsync(
            "Invented title\nInvented content of m1", Created + MemorySourceBackfillService.CreationSlack, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_MatchBelowThreshold_LeavesSourcesEmpty()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.59));

        var report = await this.sut.RunAsync(CancellationToken.None);

        Assert.Empty(this.sources["m1"]);
        Assert.Equal(0, report.Matched);
    }

    [Fact]
    public async Task RunAsync_MemoryWithSources_IsNotSearched()
    {
        this.sources["m1"] = ["msg:7"];

        var report = await this.sut.RunAsync(CancellationToken.None);

        Assert.Equal(0, report.Scanned);
        await this.matcher.DidNotReceiveWithAnyArgs().FindAsync(default!, default, default);
    }

    [Fact]
    public async Task RunAsync_SecondRun_IsIdempotent()
    {
        this.sources["m1"] = [];
        this.sources["m2"] = [];
        this.matcher.FindAsync(Arg.Is<string>(q => q.EndsWith("m1", StringComparison.Ordinal)), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.9));
        await this.sut.RunAsync(CancellationToken.None);

        var second = await this.sut.RunAsync(CancellationToken.None);

        Assert.Equal(["inferred:msg:42"], this.sources["m1"]);
        Assert.Equal(1, second.Scanned);
        Assert.Equal(0, second.Matched);
        await this.matcher.Received(1).FindAsync(Arg.Is<string>(q => q.EndsWith("m1", StringComparison.Ordinal)), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<string> messages = [];

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (this.messages)
            {
                return [.. this.messages];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var text = formatter(state, exception) + (exception is null ? string.Empty : " " + exception);
        lock (this.messages)
        {
            this.messages.Add(text);
        }
    }
}
