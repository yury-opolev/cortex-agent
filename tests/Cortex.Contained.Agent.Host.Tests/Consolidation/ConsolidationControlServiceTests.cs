using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationControlServiceTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly TempMessageStore db = new();
    private readonly InMemoryRuleTargetFiles files = new();
    private readonly string settingsPath = Path.Combine(Path.GetTempPath(), $"consolidation-control-{Guid.NewGuid():N}.json");
    private readonly ConsolidationOptions baseline = new();
    private bool runRequested;
    private bool runAccepted = true;

    public ConsolidationControlServiceTests() => this.files.Files[RuleTargets.SelfNotes] = LineOpApplierTests.Notes;

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.db.DisposeAsync();
        File.Delete(this.settingsPath);
    }

    private ConsolidationControlService Service(RuleProposalApplier applier, MaintenanceRunRecord? lastRun = null)
    {
        var settings = new ConsolidationSettingsStore(this.settingsPath, NullLogger<ConsolidationSettingsStore>.Instance);
        var provider = new ConsolidationSettingsProvider(() => this.baseline, () => settings.Current);
        return new ConsolidationControlService(
            this.db.Store,
            this.files,
            applier,
            this.db.Store,
            settings,
            () => this.baseline,
            () => provider.Current,
            () => lastRun,
            () =>
            {
                this.runRequested = true;
                return this.runAccepted;
            },
            "Europe/Paris");
    }

    private RuleProposalApplier Applier()
    {
        var time = ConsolidationTestKit.Time(30, 9);
        return new RuleProposalApplier(
            this.db.Store,
            this.files,
            new ConsolidationEventRecorder(this.db.Store, time, NullLogger<ConsolidationEventRecorder>.Instance),
            time,
            NullLogger<RuleProposalApplier>.Instance);
    }

    [Fact]
    public async Task PendingProposal_HasADiffAndResolvedEvidence()
    {
        var messageId = await this.db.Store.SaveMessageAsync("owner", "discord-dm", "user", "use 24h", ConsolidationTestKit.Local(29, 9));
        await this.db.Store.AddProposalAsync(RuleProposalStoreTests.Proposal(refs: [$"msg:{messageId}", "ev_x", "msg:999999"]), CancellationToken.None);
        using var applier = this.Applier();

        var dto = Assert.Single(await this.Service(applier).ListProposalsAsync(null, CancellationToken.None));

        Assert.False(dto.Stale);
        Assert.Equal(1, dto.OpCount);
        Assert.Contains(dto.Diff, d => d.Kind == DiffLineKinds.Added && d.Text == "- Prefer 24-hour times");
        Assert.Equal("discord-dm", dto.Evidence[0].ChannelId);
        Assert.Equal("user", dto.Evidence[0].Role);
        Assert.Equal("event", dto.Evidence[1].Kind);
        Assert.True(dto.Evidence[2].Deleted);
    }

    [Fact]
    public async Task ChangedFile_MakesThePendingProposalStale_WithoutADiff()
    {
        await this.db.Store.AddProposalAsync(RuleProposalStoreTests.Proposal(), CancellationToken.None);
        this.files.Files[RuleTargets.SelfNotes] = "## Rules\n- Be brief";
        using var applier = this.Applier();

        var dto = Assert.Single(await this.Service(applier).ListProposalsAsync("pending", CancellationToken.None));

        Assert.True(dto.Stale);
        Assert.Empty(dto.Diff);
    }

    [Fact]
    public async Task Decide_ApproveAndReject_AreRelayedToTheApplier()
    {
        var approve = RuleProposalStoreTests.Proposal();
        var reject = RuleProposalStoreTests.Proposal();
        await this.db.Store.AddProposalAsync(approve, CancellationToken.None);
        await this.db.Store.AddProposalAsync(reject, CancellationToken.None);
        using var applier = this.Applier();
        var service = this.Service(applier);

        Assert.Equal("applied", (await service.DecideAsync(approve.Id, "approve", CancellationToken.None)).Outcome);
        Assert.Equal("rejected", (await service.DecideAsync(reject.Id, "reject", CancellationToken.None)).Outcome);
        Assert.Equal(2, (await service.ListProposalsAsync("recent", CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Settings_InvalidChangeIsRefused_ValidChangeIsEffective()
    {
        using var applier = this.Applier();
        var service = this.Service(applier, new MaintenanceRunRecord(3, ConsolidationRunner.TaskName, new DateOnly(2026, 11, 29), MaintenanceStatuses.Completed, ConsolidationTestKit.Local(30, 3, 30), ConsolidationTestKit.Local(30, 3, 45)));

        var refused = await service.UpdateSettingsAsync(new ConsolidationSettingsPatchDto { StartTime = "06:00" }, CancellationToken.None);
        var applied = await service.UpdateSettingsAsync(new ConsolidationSettingsPatchDto { AutoApplyLowRisk = true, MaxLlmCalls = 20 }, CancellationToken.None);

        Assert.False(refused.Applied);
        Assert.NotEmpty(refused.Errors);
        Assert.True(applied.Applied);
        Assert.True(applied.Settings.AutoApplyLowRisk);
        Assert.Equal(20, applied.Settings.MaxLlmCalls);
        Assert.Equal("Europe/Paris", applied.Settings.TimeZone);
        Assert.Equal("2026-11-29", applied.Settings.LastRun!.TargetDate);
    }

    [Fact]
    public async Task RunNow_RespectsEnabledAndRunningState()
    {
        using var applier = this.Applier();
        var service = this.Service(applier);

        Assert.True(service.RunNow().Started);
        this.runAccepted = false;
        Assert.Equal("already_running", service.RunNow().Reason);

        this.runRequested = false;
        await service.UpdateSettingsAsync(new ConsolidationSettingsPatchDto { Enabled = false }, CancellationToken.None);
        Assert.Equal("disabled", service.RunNow().Reason);
        Assert.False(this.runRequested);
    }
}
