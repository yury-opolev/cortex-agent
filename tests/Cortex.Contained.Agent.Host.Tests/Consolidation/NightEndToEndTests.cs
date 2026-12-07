using System.Text.RegularExpressions;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

/// <summary>A whole night on temp stores with a scripted LLM (spec §11 integration).</summary>
public sealed partial class NightEndToEndTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"night-{Guid.NewGuid():N}");
    private readonly TempMessageStore db = new();
    private readonly InMemoryRuleTargetFiles files = new();
    private readonly ScriptedLlm llm = new();
    private readonly List<HygieneMemory> memories = [];
    private readonly List<string> deleted = [];

    public NightEndToEndTests() => this.files.Files[RuleTargets.SelfNotes] = LineOpApplierTests.Notes;

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.db.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    [GeneratedRegex("\"id\":\"(?<id>[^\"]+)\"")]
    private static partial Regex IdInPrompt();

    [GeneratedRegex(@"msg:\d+")]
    private static partial Regex MessageRef();

    private string Answer(string system, string user)
    {
        if (system == HygieneJudge.SystemPrompt)
        {
            var ids = IdInPrompt().Matches(user).Select(m => m.Groups["id"].Value);
            return "{\"decisions\":[" + string.Join(",", ids.Select(id => id == "dentist"
                ? "{\"id\":\"dentist\",\"action\":\"invalidate\",\"reason\":\"expired\"}"
                : $"{{\"id\":\"{id}\",\"action\":\"keep\"}}")) + "]}";
        }

        if (system.StartsWith(ReviewPrompts.ReviewerMarker, StringComparison.Ordinal))
        {
            var reference = MessageRef().Match(user).Value;
            return "{\"lessons\":[{\"kind\":\"preference\",\"target\":\"self-notes\",\"refs\":[\"" + reference + "\"],\"lesson\":\"The owner wants 24-hour times.\"}]}";
        }

        return system.StartsWith(ReviewPrompts.CuratorMarker, StringComparison.Ordinal)
            ? """{"rationale":"The owner asked for 24-hour times.","ops":[{"op":"add","afterHeading":"Tips","text":"- Prefer 24-hour times"}]}"""
            : "{}";
    }

    [Fact]
    public async Task OneNight_InvalidatesTheExpiredMemory_ProposesOneRule_AndRecordsTheRun()
    {
        using var maintenance = new MaintenanceStore(this.dir);
        var time = ConsolidationTestKit.Time(30, 3, 30);
        var clock = ConsolidationTestKit.Clock(time);
        this.llm.Answer(this.Answer);
        var messageId = await this.db.Store.SaveMessageAsync("owner", "webchat-default", "user", "Please always use 24-hour times.", ConsolidationTestKit.Local(29, 18));
        this.memories.Add(new HygieneMemory("dentist", "Dentist appointment on 2026-11-27", ConsolidationTestKit.Local(20, 9), ConsolidationTestKit.Local(20, 9), [$"msg:{messageId}"]));
        // This night exercises review and curate, which are paused by default (increment 2 redesigns them).
        var options = new ConsolidationOptions { PausedSteps = string.Empty };
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("memory-model");
        var events = new ConsolidationEventRecorder(this.db.Store, time, NullLogger<ConsolidationEventRecorder>.Instance);
        var consolidationLlm = new ConsolidationLlm(this.llm, models, () => options, NullLogger<ConsolidationLlm>.Instance);
        var source = Substitute.For<IHygieneMemorySource>();
        source.ListAllAsync(Arg.Any<CancellationToken>()).Returns(_ => this.memories.ToList());
        source.FindNeighboursAsync(default!, default, default, default).ReturnsForAnyArgs(new List<HygieneMemory>());
        var invalidator = Substitute.For<IMemoryInvalidator>();
        invalidator.InvalidateAsync(Arg.Do<HygieneInvalidation>(i => this.deleted.Add(i.Victim.MemoryId)), Arg.Any<CancellationToken>()).Returns(true);
        using var activity = new FakeActivity();
        using var applier = new RuleProposalApplier(this.db.Store, this.files, events, time, NullLogger<RuleProposalApplier>.Instance);
        IConsolidationStep[] steps =
        [
            new HooksStep([new ProposalExpiryHook(this.db.Store, () => options, events, time)], NullLogger<HooksStep>.Instance),
            new MemoryHygieneStep(source, invalidator, consolidationLlm, maintenance, _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal)), () => true, () => options, events, NullLogger<MemoryHygieneStep>.Instance),
            new RuleReviewStep(this.db.Store, this.db.Store, this.db.Store, this.files, consolidationLlm, maintenance, time, NullLogger<RuleReviewStep>.Instance),
            new RuleCurateStep(this.db.Store, this.files, new RefTrustResolver(this.db.Store, this.db.Store), applier, consolidationLlm, () => options, events, time, NullLogger<RuleCurateStep>.Instance),
        ];
        var runner = new ConsolidationRunner(steps, maintenance, activity, clock, time, () => options, events, NullLogger<ConsolidationRunner>.Instance);

        var outcome = await runner.RunAsync(NightlyWindow.For(new DateOnly(2026, 11, 30), ConsolidationTestKit.Paris, new TimeOnly(3, 30), new TimeOnly(6, 0)), CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.Completed, outcome);
        Assert.Equal(["dentist"], this.deleted);
        var proposal = Assert.Single(await this.db.Store.ListProposalsAsync(RuleProposalStates.Pending, 10, CancellationToken.None));
        Assert.Equal(ProposalRiskLevels.Low, proposal.Risk);
        Assert.Equal([$"msg:{messageId}"], proposal.EvidenceRefs);
        var run = await this.db.Store.ListByTypesAsync([EventTypes.ConsolidationRun, EventTypes.MemoryInvalidated, EventTypes.RuleProposed], ConsolidationTestKit.Local(1, 0), ConsolidationTestKit.Local(1, 0, month: 12), 10, CancellationToken.None);
        Assert.Equal([EventTypes.ConsolidationRun, EventTypes.RuleProposed, EventTypes.MemoryInvalidated], run.Select(e => e.Type).Distinct());

        await this.db.Store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("webchat-default", null)), CancellationToken.None);

        Assert.Null(await this.db.Store.GetProposalAsync(proposal.Id, CancellationToken.None));
    }
}
