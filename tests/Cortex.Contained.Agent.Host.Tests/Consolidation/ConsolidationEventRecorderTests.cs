using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationEventRecorderTests
{
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly List<EventDraft> drafts = [];

    public ConsolidationEventRecorderTests() =>
        this.log.AppendAsync(Arg.Do<EventDraft>(this.drafts.Add), Arg.Any<CancellationToken>()).Returns("ev_1");

    private ConsolidationEventRecorder Recorder(IStorageState? storage = null) =>
        new(this.log, new FakeTimeProvider(ConsolidationTestKit.Local(30, 4)), NullLogger<ConsolidationEventRecorder>.Instance, storage);

    [Fact]
    public async Task RunAsync_WritesAContentFreeRunEvent()
    {
        MaintenanceStepRecord[] steps =
        [
            new(7, ConsolidationSteps.Hooks, MaintenanceStatuses.Done, null, 0, "{\"memory_compaction\":2}", ConsolidationTestKit.Local(30, 4)),
            new(7, ConsolidationSteps.Hygiene, MaintenanceStatuses.Paused, "recent|638|m1|0", 3, null, ConsolidationTestKit.Local(30, 4)),
        ];

        await this.Recorder().RunAsync(7, new DateOnly(2026, 11, 29), MaintenanceStatuses.Partial, steps, CancellationToken.None);

        var draft = Assert.Single(this.drafts);
        Assert.Equal(EventTypes.ConsolidationRun, draft.Type);
        Assert.Equal(AuthorKinds.System, draft.AuthorKind);
        Assert.Equal("nightly:7", draft.RunId);
        Assert.Equal(["runId", "targetDate", "status", "steps"], draft.Payload.Select(p => p.Key).ToArray());
        Assert.Equal("2026-11-29", draft.Payload["targetDate"]!.GetValue<string>());
        Assert.Equal(2, draft.Payload["steps"]![ConsolidationSteps.Hooks]!["counts"]!["memory_compaction"]!.GetValue<int>());
        Assert.Equal(3, draft.Payload["steps"]![ConsolidationSteps.Hygiene]!["llmCalls"]!.GetValue<int>());
        Assert.DoesNotContain("cursor", draft.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StorageLocked_SkipsTheAppend()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        await this.Recorder(storage).RunAsync(7, new DateOnly(2026, 11, 29), MaintenanceStatuses.Completed, [], CancellationToken.None);

        Assert.Empty(this.drafts);
    }

    [Fact]
    public async Task AppendFailure_IsSwallowed()
    {
        this.log.AppendAsync(Arg.Any<EventDraft>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db"));

        await this.Recorder().RunAsync(7, new DateOnly(2026, 11, 29), MaintenanceStatuses.Completed, [], CancellationToken.None);
    }

    [Fact]
    public void NewProposalAndLessonIds_HaveTheirPrefixes()
    {
        Assert.True(EventIds.IsProposalId(EventIds.NewProposalId()));
        Assert.StartsWith("rl_", EventIds.NewLessonId(), StringComparison.Ordinal);
        Assert.False(EventIds.IsProposalId("rp_xyz"));
    }


    [Fact]
    public async Task MemoryInvalidated_CarriesIdsAndRefsOnly()
    {
        var victim = new HygieneMemory("old", "Lives in Lyon", ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(20, 9), ["msg:1", "inferred:msg:4"]);
        var survivor = new HygieneMemory("new", "Moved to Paris", ConsolidationTestKit.Local(29, 9), ConsolidationTestKit.Local(29, 9), ["msg:2"]);

        await this.Recorder().MemoryInvalidatedAsync(7, new HygieneInvalidation(victim, HygieneReasons.Contradicted, survivor), CancellationToken.None);

        var draft = Assert.Single(this.drafts);
        Assert.Equal(EventTypes.MemoryInvalidated, draft.Type);
        Assert.Equal(["memoryId", "reason", "sources", "evidenceRefs", "supersededBy"], draft.Payload.Select(p => p.Key).ToArray());
        Assert.Equal("new", draft.Payload["supersededBy"]!.GetValue<string>());
        Assert.Equal(2, draft.Payload["sources"]!.AsArray().Count);
        Assert.Equal("msg:2", draft.Payload["evidenceRefs"]![0]!.GetValue<string>());
        Assert.DoesNotContain("Lyon", draft.Payload.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Paris", draft.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemoryVerified_CarriesIdsKindVerdictActionAndRefsOnly()
    {
        await this.Recorder().MemoryVerifiedAsync(7, "gym", VerifyKinds.Fact, VerifyVerdicts.Outdated, VerifyActions.Updated, ["msg:11"], CancellationToken.None);

        var draft = Assert.Single(this.drafts);
        Assert.Equal(EventTypes.MemoryVerified, draft.Type);
        Assert.Equal(AuthorKinds.System, draft.AuthorKind);
        Assert.Equal("nightly:7", draft.RunId);
        Assert.Equal(["memoryId", "kind", "verdict", "action", "refs"], draft.Payload.Select(p => p.Key).ToArray());
        Assert.Equal("outdated", draft.Payload["verdict"]!.GetValue<string>());
        Assert.Equal("msg:11", draft.Payload["refs"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task MemoryInvalidated_WithExplicitEvidence_UsesThoseRefs()
    {
        var victim = new HygieneMemory("fresh", "text", ConsolidationTestKit.Local(29, 23), ConsolidationTestKit.Local(29, 23), ["msg:11"]);

        await this.Recorder().MemoryInvalidatedAsync(7, new HygieneInvalidation(victim, HygieneReasons.Unsupported, null), ["msg:14"], CancellationToken.None);

        var draft = Assert.Single(this.drafts);
        Assert.Equal("unsupported", draft.Payload["reason"]!.GetValue<string>());
        Assert.Equal("msg:11", draft.Payload["sources"]![0]!.GetValue<string>());
        Assert.Equal("msg:14", draft.Payload["evidenceRefs"]![0]!.GetValue<string>());
        Assert.Null(draft.Payload["supersededBy"]);
    }
}
