using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.RichPrompt;

public sealed class RichPromptSourceTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private readonly string skillsRoot = Path.Combine(Path.GetTempPath(), "rich-skills-" + Guid.NewGuid().ToString("N"));
    private readonly string verdicts = Path.Combine(Path.GetTempPath(), "rich-verdicts-" + Guid.NewGuid().ToString("N") + ".json");

    public RichPromptSourceTests()
    {
        Directory.CreateDirectory(Path.Combine(this.skillsRoot, "focus"));
        File.WriteAllText(Path.Combine(this.skillsRoot, "focus", "SKILL.md"), "---\nname: focus\ndescription: Deep work\n---\nTurn off notifications.\n");
    }

    public void Dispose()
    {
        Directory.Delete(this.skillsRoot, recursive: true);
        File.Delete(this.verdicts);
    }

    private RichPromptSource ApprovingSource(IMemoryManagementService management, SkillRegistry skills, RichPromptGeneration? generation = null)
    {
        var vetter = Substitute.For<ISkillVetter>();
        vetter.VetAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new SkillVettingResult(SkillVettingStatus.Approved, []));
        return new RichPromptSource(management, _ => Hidden(), skills, vetter, new SkillVerdictStore(this.verdicts, NullLogger<SkillVerdictStore>.Instance), new FakeTimeProvider(At), generation);
    }

    private static MemoryItem Memory(string id, string title, string tag, string content) =>
        new() { MemoryId = id, Title = title, Content = content, Tags = [tag], CreatedAt = At.AddDays(-1), UpdatedAt = At.AddDays(-1) };

    // Serves the pages in order: the page whose first item sits at the requested offset.
    private static IMemoryManagementService Pages(int total, params MemoryItem[][] pages)
    {
        var service = Substitute.For<IMemoryManagementService>();
        service.ListAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var offset = call.ArgAt<int>(1);
            var start = 0;
            foreach (var page in pages)
            {
                if (start == offset)
                {
                    return Task.FromResult(new MemoryListResult { Items = page, TotalCount = total });
                }

                start += page.Length;
            }

            return Task.FromResult(new MemoryListResult { Items = Array.Empty<MemoryItem>(), TotalCount = total });
        });
        return service;
    }

    private static Task<IReadOnlySet<string>> Hidden(params string[] ids) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(ids, StringComparer.Ordinal));

    [Fact]
    public async Task ListMemoriesAsync_ReadsEveryPage_LeavesQuarantinedOut_AndKeepsADuplicateOnce()
    {
        var source = new RichPromptSource(
            Pages(3, [Memory("m1", "Gym plan", "gym", "a"), Memory("m2", "Purged topic", "gym", "b")], [Memory("m1", "Gym plan", "gym", "a"), Memory("m3", "", "", "Untitled note")]),
            _ => Hidden("m2"),
            null);

        var memories = await source.ListMemoriesAsync(CancellationToken.None);

        Assert.Equal([new RichPromptMemory("gym", "Gym plan"), new RichPromptMemory("other", "Untitled note")], memories);
    }

    [Fact]
    public async Task ListSkillsAsync_ReadsTheFullText()
    {
        var source = this.ApprovingSource(Pages(0), new SkillRegistry(this.skillsRoot));
        await source.ListSkillsAsync(CancellationToken.None);
        await source.VettingPass;

        var skill = Assert.Single(await source.ListSkillsAsync(CancellationToken.None));

        Assert.Equal(new RichPromptSkill("focus", "---\nname: focus\ndescription: Deep work\n---\nTurn off notifications.\n"), skill);
    }

    [Fact]
    public async Task TheLiveSection_IsTheReplaysS1Extras_PlusTheFenceAndTheDataNote()
    {
        MemoryItem[] items =
        [
            Memory("m1", "Gym plan", "gym", "Day A squats"),
            Memory("m2", "RTX 5090 wish", "hardware", "wants one"),
            Memory("m3", string.Empty, string.Empty, "Prefers oat milk in coffee and never takes sugar; asks for it at every cafe visit"),
            Memory("m4", "Rest timers", "gym", "90 s between sets"),
        ];
        var management = Pages(items.Length, items);
        var skills = new SkillRegistry(this.skillsRoot);
        var replay = (await new ReplayKnowledgeBuilder(management, skills).BuildAsync(SystemPromptExtras.IndexAndSkills, At, 1000, 1_000_000, CancellationToken.None)).Text;
        var generation = new RichPromptGeneration();
        var source = this.ApprovingSource(management, skills, generation);
        using var snapshot = new RichPromptSnapshot(source, generation, new FakeTimeProvider(At), TimeZoneInfo.Utc, NullLogger<RichPromptSnapshot>.Instance);
        await snapshot.GetAsync(CancellationToken.None);
        await source.VettingPass;

        var live = (await snapshot.GetAsync(CancellationToken.None))!.Compose(includeTitles: true);

        const string ReplayIntro = "What your long-term memory holds, by topic, as of 2026-11-30. Search memory before stating a detail.\n";
        var unfenced = live
            .Replace(RichPromptRenderer.Intro(new DateOnly(2026, 11, 30)), ReplayIntro, StringComparison.Ordinal)
            .Replace(RichPromptRenderer.FenceOpen, string.Empty, StringComparison.Ordinal)
            .Replace(RichPromptRenderer.FenceClose, string.Empty, StringComparison.Ordinal)
            .Replace(RichPromptRenderer.SkillsIntro + RichPromptRenderer.SkillsFenceOpen, string.Empty, StringComparison.Ordinal)
            .Replace(RichPromptRenderer.SkillsFenceClose, string.Empty, StringComparison.Ordinal);
        Assert.Equal(replay, unfenced);
    }
}
