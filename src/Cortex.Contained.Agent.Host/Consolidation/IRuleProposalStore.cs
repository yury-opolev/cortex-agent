namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Rule proposals and review lessons (implemented by <c>MessageStore</c>: encrypted, erased with cited messages).</summary>
public interface IRuleProposalStore
{
    /// <summary>Stores a new proposal.</summary>
    Task AddProposalAsync(RuleProposal proposal, CancellationToken cancellationToken);

    /// <summary>The proposal, or null.</summary>
    Task<RuleProposal?> GetProposalAsync(string proposalId, CancellationToken cancellationToken);

    /// <summary>Proposals in <paramref name="state"/>, newest first.</summary>
    Task<IReadOnlyList<RuleProposal>> ListProposalsAsync(string state, int limit, CancellationToken cancellationToken);

    /// <summary>Decided proposals (any state but pending), most recently decided first.</summary>
    Task<IReadOnlyList<RuleProposal>> ListDecidedProposalsAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Number of pending proposals.</summary>
    Task<int> CountPendingProposalsAsync(CancellationToken cancellationToken);

    /// <summary>Moves a pending proposal to <paramref name="state"/>; false when it is not pending.</summary>
    Task<bool> DecideProposalAsync(string proposalId, string state, string decidedBy, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Proposals rejected at or after <paramref name="since"/>.</summary>
    Task<IReadOnlyList<RuleProposal>> ListRejectedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Expires pending proposals created before <paramref name="createdBefore"/>; returns their ids.</summary>
    Task<IReadOnlyList<string>> ExpirePendingAsync(DateTimeOffset createdBefore, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Stores lessons.</summary>
    Task AddLessonsAsync(IReadOnlyList<RuleLesson> lessons, CancellationToken cancellationToken);

    /// <summary>Lessons not yet consumed, oldest first.</summary>
    Task<IReadOnlyList<RuleLesson>> ListOpenLessonsAsync(CancellationToken cancellationToken);

    /// <summary>Marks lessons consumed.</summary>
    Task MarkLessonsConsumedAsync(IReadOnlyCollection<string> lessonIds, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Deletes lessons created before <paramref name="createdBefore"/>; returns how many.</summary>
    Task<int> PruneLessonsAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken);
}
