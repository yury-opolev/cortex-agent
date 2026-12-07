using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>Agent-side facade behind <c>IWorkingMemoryHub</c> (keeps <c>AgentHub</c> thin): owner view, clear, experiment switches.</summary>
public sealed class WorkingMemoryControlService
{
    private readonly IWorkingMemoryStore store;
    private readonly IWorkingMemoryRuntime runtime;
    private readonly ExperimentSettingsStore settings;
    private readonly Func<WorkingMemoryOptions> effective;
    private readonly TimeProvider time;
    private readonly IStorageState? storage;
    private readonly RichPromptGeneration? richPrompt;

    /// <summary>Creates the service; <paramref name="richPrompt"/> (optional) is invalidated when the rich system prompt is switched on.</summary>
    public WorkingMemoryControlService(
        IWorkingMemoryStore store,
        IWorkingMemoryRuntime runtime,
        ExperimentSettingsStore settings,
        Func<WorkingMemoryOptions> effective,
        TimeProvider time,
        IStorageState? storage = null,
        RichPromptGeneration? richPrompt = null)
    {
        this.richPrompt = richPrompt;
        this.store = store;
        this.runtime = runtime;
        this.settings = settings;
        this.effective = effective;
        this.time = time;
        this.storage = storage;
    }

    /// <summary>The latest working memory with, per thread, whether Emma currently sees it.</summary>
    public async Task<WorkingMemoryViewDto> GetAsync(CancellationToken cancellationToken)
    {
        var options = this.effective();
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new WorkingMemoryViewDto { Available = false, Enabled = options.Enabled, MaxThreads = options.MaxThreads, ThreadTtlHours = options.ThreadTtlHours };
        }

        var latest = await this.store.GetLatestWorkingMemoryAsync(cancellationToken).ConfigureAwait(false);
        var threads = latest?.Threads ?? [];
        var shown = WorkingMemoryRenderer.Visible(threads, this.time.GetUtcNow(), options.MaxThreads, options.ThreadTtlHours)
            .Select(t => t.Id)
            .ToHashSet(StringComparer.Ordinal);
        return new WorkingMemoryViewDto
        {
            Available = true,
            Enabled = options.Enabled,
            Version = latest?.Version ?? 0,
            UpdatedAt = latest?.UpdatedAt,
            MaxThreads = options.MaxThreads,
            ThreadTtlHours = options.ThreadTtlHours,
            Threads = [.. threads.Select(t => new WorkingMemoryThreadDto
            {
                Id = t.Id,
                Title = t.Title,
                State = t.State,
                Channels = t.Channels,
                StartedAt = t.StartedAt,
                TouchedAt = t.TouchedAt,
                Refs = t.Refs,
                Shown = shown.Contains(t.Id),
            })],
        };
    }

    /// <summary>Deletes all versions (owner "Clear").</summary>
    public async Task<WorkingMemoryClearResultDto> ClearAsync(CancellationToken cancellationToken) =>
        new() { DeletedVersions = await this.runtime.ClearAsync("owner", cancellationToken).ConfigureAwait(false) };

    /// <summary>The effective switches.</summary>
    public ExperimentSettingsDto GetExperiments()
    {
        var options = this.effective();
        return new ExperimentSettingsDto
        {
            WorkingMemory = options.Enabled,
            CompactWindow = options.CompactWindow,
            LongCacheTtl = options.LongCacheTtl,
            TailPlacement = options.TailPlacement == TailPlacement.Before ? "before" : "after",
            RichSystemPrompt = options.RichSystemPrompt,
            Overridden = ExperimentSettings.OverriddenNames(this.settings.Current),
        };
    }

    /// <summary>Validates and persists <paramref name="patch"/>; applies on the next prompt build or update.</summary>
    public ExperimentSettingsUpdateResultDto SetExperiments(ExperimentSettingsPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        TailPlacement? placement = null;
        if (patch.TailPlacement is { } text)
        {
            if (string.Equals(text, "after", StringComparison.OrdinalIgnoreCase))
            {
                placement = TailPlacement.After;
            }
            else if (string.Equals(text, "before", StringComparison.OrdinalIgnoreCase))
            {
                placement = TailPlacement.Before;
            }
            else
            {
                return new ExperimentSettingsUpdateResultDto { Applied = false, Errors = ["tailPlacement must be after or before."], Settings = this.GetExperiments() };
            }
        }

        var wasRich = this.effective().RichSystemPrompt;
        var result = this.settings.Apply(
            new ExperimentOverrides
            {
                WorkingMemory = patch.WorkingMemory,
                CompactWindow = patch.CompactWindow,
                LongCacheTtl = patch.LongCacheTtl,
                TailPlacement = placement,
                RichSystemPrompt = patch.RichSystemPrompt,
            },
            patch.ResetToDefaults);
        if (result.Applied && !wasRich && this.effective().RichSystemPrompt)
        {
            // Switched on: start from a fresh snapshot rather than one built before the switch was last turned off.
            this.richPrompt?.Invalidate(RichPromptRefreshReasons.SwitchOn);
        }

        return new ExperimentSettingsUpdateResultDto { Applied = result.Applied, Errors = result.Errors, Settings = this.GetExperiments() };
    }
}
