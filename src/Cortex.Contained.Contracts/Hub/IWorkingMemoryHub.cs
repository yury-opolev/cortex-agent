namespace Cortex.Contained.Contracts.Hub;

/// <summary>Working memory and the experiment switches (Bridge "On Emma's mind" and Settings → Experiments). Part of <see cref="IAgentHub"/>.</summary>
public interface IWorkingMemoryHub
{
    /// <summary>The latest working memory, read-only.</summary>
    Task<WorkingMemoryViewDto> GetWorkingMemory();

    /// <summary>Deletes all working-memory versions.</summary>
    Task<WorkingMemoryClearResultDto> ClearWorkingMemory();

    /// <summary>The effective experiment switches.</summary>
    Task<ExperimentSettingsDto> GetExperimentSettings();

    /// <summary>Validates, persists and applies a switch change (no deploy).</summary>
    Task<ExperimentSettingsUpdateResultDto> SetExperimentSettings(ExperimentSettingsPatchDto patch);
}
