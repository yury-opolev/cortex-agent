using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Events;

/// <summary>Successful tool results are collected per run and become the sources of memories written in it.</summary>
public sealed class RunEvidenceTests
{
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly SubagentEvidenceIndex subagents = new();
    private int counter;

    public RunEvidenceTests() =>
        this.log.AppendAsync(Arg.Any<EventDraft>(), Arg.Any<CancellationToken>()).Returns(_ => $"ev_{Interlocked.Increment(ref this.counter):D3}");

    [Fact]
    public async Task CurrentTurn_ScheduledRunWithResults_ListsNewestFirstWithoutMemoryOrFailedResults()
    {
        var run = new RunProvenance("run_s", AuthorKinds.ScheduledTask, "t1", "ch", null);
        using (RunScope.Begin(run))
        {
            await this.RecordAsync("run_command", ok: true);
            await this.RecordAsync("memory_search", ok: true);
            await this.RecordAsync("file_read", ok: false);
            await this.RecordAsync("grep", ok: true);
            await this.RecordAsync("memory_ingest", ok: true);

            Assert.Equal(["ev_001", "ev_004"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task CurrentTurn_MoreResultsThanCap_KeepsFiveNewest()
    {
        using (RunScope.Begin(new RunProvenance("run_c", AuthorKinds.Timer, null, "ch", null)))
        {
            for (var i = 0; i < 7; i++)
            {
                await this.RecordAsync("run_command", ok: true);
            }

            Assert.Equal(["ev_003", "ev_004", "ev_005", "ev_006", "ev_007"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task CurrentTurn_ConversationTurnWithResult_OwnerMessageFirst()
    {
        var run = new RunProvenance("run_m", AuthorKinds.Main, null, "ch", null) { UserMessageRowId = 42 };
        using (RunScope.Begin(run))
        {
            await this.RecordAsync("run_command", ok: true);

            Assert.Equal(["ev_001", "msg:42"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task CurrentTurn_SubagentRun_ListsItsOwnEvidence()
    {
        using (RunScope.Begin(RunProvenance.ForSubagent("sa-1")))
        {
            await this.RecordAsync("run_command", ok: true);

            Assert.Equal(["ev_001"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task CurrentTurn_FollowUpWithoutOwnEvidence_UsesSubagentEvidence()
    {
        using (RunScope.Begin(RunProvenance.ForSubagent("sa-1")))
        {
            await this.RecordAsync("run_command", ok: true);
            await this.RecordAsync("grep", ok: true);
        }

        var followUp = this.FollowUp("sa-1");
        using (RunScope.Begin(followUp))
        {
            Assert.Equal(["ev_001", "ev_002"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task CurrentTurn_FollowUpWithOwnEvidence_OwnFirstThenSubagentUpToFive()
    {
        using (RunScope.Begin(RunProvenance.ForSubagent("sa-1")))
        {
            for (var i = 0; i < 4; i++)
            {
                await this.RecordAsync("run_command", ok: true);
            }
        }

        var followUp = this.FollowUp("sa-1");
        using (RunScope.Begin(followUp))
        {
            await this.RecordAsync("file_read", ok: true);

            Assert.Equal(["ev_001", "ev_002", "ev_003", "ev_004", "ev_005"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public void CurrentTurn_FollowUpOnUnknownSubagent_IsEmpty()
    {
        using (RunScope.Begin(this.FollowUp("sa-gone")))
        {
            Assert.Empty(MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public void CurrentTurn_NoResultsAndNoOwnerMessage_IsEmpty()
    {
        using (RunScope.Begin(new RunProvenance("run_e", AuthorKinds.ScheduledTask, "t1", "ch", null)))
        {
            Assert.Empty(MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task RecordResultAsync_StorageLocked_AddsNothing()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);
        var recorder = new ToolEventRecorder(this.log, new ToolEventPayloads(new KnownSecrets()), NullLogger<ToolEventRecorder>.Instance, storage, subagentEvidence: this.subagents);

        using (RunScope.Begin(new RunProvenance("run_l", AuthorKinds.ScheduledTask, "t1", "ch", null)))
        {
            await recorder.RecordResultAsync(new LlmToolCall { Id = "c", Name = "run_command", Arguments = "{}" }, null, AgentToolResult.Ok("x"), null, null, CancellationToken.None);

            Assert.Empty(MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public async Task CurrentTurn_InterleavedRuns_NeverMixEvidence()
    {
        async Task<IReadOnlyList<string>> RunAsync(string runId, int results)
        {
            using (RunScope.Begin(new RunProvenance(runId, AuthorKinds.ScheduledTask, runId, "ch", null)))
            {
                for (var i = 0; i < results; i++)
                {
                    await this.RecordAsync("run_command", ok: true);
                    await Task.Yield();
                }

                return MemorySources.CurrentTurn();
            }
        }

        var results = await Task.WhenAll(RunAsync("run_a", 3), RunAsync("run_b", 3));

        Assert.Equal(6, results.SelectMany(r => r).Distinct().Count());
        Assert.All(results, r => Assert.Equal(3, r.Count));
    }

    [Fact]
    public async Task CurrentTurn_FollowUpDrainsSecondCompletion_OwnThenFirstThenSecondCappedAtFive()
    {
        using (RunScope.Begin(RunProvenance.ForSubagent("sa-1")))
        {
            await this.RecordAsync("run_command", ok: true);
            await this.RecordAsync("run_command", ok: true);
        }

        using (RunScope.Begin(RunProvenance.ForSubagent("sa-2")))
        {
            await this.RecordAsync("grep", ok: true);
            await this.RecordAsync("grep", ok: true);
        }

        var followUp = this.FollowUp("sa-1");
        using (RunScope.Begin(followUp))
        {
            await this.RecordAsync("file_read", ok: true);
            this.subagents.Inherit(RunScope.Current!, "sa-2");

            // newest-first priority: own ev_005, sa-1 ev_002, ev_001, sa-2 ev_004, ev_003 → store order is the reverse
            Assert.Equal(["ev_003", "ev_004", "ev_001", "ev_002", "ev_005"], MemorySources.CurrentTurn());
        }
    }

    [Fact]
    public void Inherit_Twice_AppendsAndDeduplicates()
    {
        var evidence = new RunEvidence();
        evidence.Inherit(["ev_b", "ev_a"]);
        evidence.Inherit(["ev_d", "ev_a"]);

        Assert.Equal(["ev_b", "ev_a", "ev_d"], evidence.Resolve(5));
    }

    [Fact]
    public void Add_BeyondFiftyIds_KeepsTheNewest()
    {
        var evidence = new RunEvidence();
        for (var i = 1; i <= 60; i++)
        {
            evidence.Add($"ev_{i:D3}");
        }

        var all = evidence.Own(100);
        Assert.Equal(RunEvidence.MaxKept, all.Count);
        Assert.Equal("ev_060", all[0]);
        Assert.Equal("ev_011", all[^1]);
    }

    [Fact]
    public void Add_BeyondTaskCap_EvictsTheOldestSubagent()
    {
        var index = new SubagentEvidenceIndex();
        for (var i = 0; i <= SubagentEvidenceIndex.MaxTasks; i++)
        {
            index.Add($"sa-{i}", $"ev_{i}");
        }

        var evicted = RunProvenance.ForMessage(new AgentMessage { Source = AgentMessageSource.SubagentCompletion, ConversationId = "c", ChannelId = "ch", Text = "t", SubagentTaskId = "sa-0" });
        var kept = RunProvenance.ForMessage(new AgentMessage { Source = AgentMessageSource.SubagentCompletion, ConversationId = "c", ChannelId = "ch", Text = "t", SubagentTaskId = "sa-1" });
        index.Inherit(evicted);
        index.Inherit(kept);

        Assert.Empty(evicted.Evidence.Resolve(5));
        Assert.Equal(["ev_1"], kept.Evidence.Resolve(5));
    }

    [Theory]
    [InlineData("send_message")]
    [InlineData("todos_write")]
    [InlineData("self_notes_write")]
    [InlineData("sub_agent_start")]
    [InlineData("history_read")]
    [InlineData("event_get")]
    [InlineData("MEMORY_SEARCH")]
    [InlineData("memory_delete")]
    public void CountsAsEvidence_HousekeepingAndMemoryTools_IsFalse(string tool) =>
        Assert.False(RunEvidence.CountsAsEvidence(tool));

    [Theory]
    [InlineData("run_command")]
    [InlineData("file_read")]
    [InlineData("mcp__calendar__list")]
    public void CountsAsEvidence_RealTools_IsTrue(string tool) =>
        Assert.True(RunEvidence.CountsAsEvidence(tool));

    [Fact]
    public void UserMessageCopy_SharesTheRunEvidence()
    {
        var run = new RunProvenance("run_k", AuthorKinds.Main, null, "ch", null);

        var copy = run with { UserMessageRowId = 5 };
        run.Evidence.Add("ev_a");

        Assert.Same(run.Evidence, copy.Evidence);
        Assert.Equal(["ev_a"], copy.Evidence.Resolve(5));
    }

    private RunProvenance FollowUp(string subagentId)
    {
        var run = RunProvenance.ForMessage(new AgentMessage
        {
            Source = AgentMessageSource.SubagentCompletion,
            ConversationId = "conv",
            ChannelId = "ch",
            Text = "done",
            SubagentTaskId = subagentId,
        });
        this.subagents.Inherit(run);
        return run;
    }

    private Task<string?> RecordAsync(string tool, bool ok) =>
        this.Recorder().RecordResultAsync(
            new LlmToolCall { Id = "c", Name = tool, Arguments = "{}" },
            null,
            ok ? AgentToolResult.Ok("x") : AgentToolResult.Fail("x"),
            null,
            null,
            CancellationToken.None);

    private ToolEventRecorder Recorder() =>
        new(this.log, new ToolEventPayloads(new KnownSecrets()), NullLogger<ToolEventRecorder>.Instance, subagentEvidence: this.subagents);
}
