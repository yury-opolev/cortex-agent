namespace Cortex.Contained.Contracts.Hub;

/// <summary>Working memory (Bridge "On Emma's mind"). Part of <see cref="IAgentHub"/>.</summary>
public interface IWorkingMemoryHub
{
    /// <summary>The latest working memory, read-only.</summary>
    Task<WorkingMemoryViewDto> GetWorkingMemory();

    /// <summary>Deletes all working-memory versions.</summary>
    Task<WorkingMemoryClearResultDto> ClearWorkingMemory();
}
