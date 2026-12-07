using Cortex.Contained.Agent.Host.RichPrompt;

namespace Cortex.Contained.Agent.Host.Tests.RichPrompt;

/// <summary>An in-memory <see cref="IRichPromptSource"/>: the listing is copied before <see cref="OnList"/> runs.</summary>
internal sealed class FakeRichPromptSource : IRichPromptSource
{
    public List<RichPromptMemory> Memories { get; } = [];

    public List<RichPromptSkill> Skills { get; } = [];

    public int ListCalls { get; private set; }

    public List<bool> VetRequests { get; } = [];

    public Action? OnList { get; set; }

    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<RichPromptMemory>> ListMemoriesAsync(CancellationToken cancellationToken)
    {
        this.ListCalls++;
        if (this.Failure is { } failure)
        {
            return Task.FromException<IReadOnlyList<RichPromptMemory>>(failure);
        }

        IReadOnlyList<RichPromptMemory> copy = [.. this.Memories];
        this.OnList?.Invoke();
        return Task.FromResult(copy);
    }

    public Task<IReadOnlyList<RichPromptSkill>> ListSkillsAsync(bool vetPending, CancellationToken cancellationToken)
    {
        this.VetRequests.Add(vetPending);
        IReadOnlyList<RichPromptSkill> copy = [.. this.Skills];
        return Task.FromResult(copy);
    }
}
