using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Tests.RichPrompt;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>The rich system prompt (eval S1): last in the cached system prompt, replacing the compact index, private channels only.</summary>
public sealed class PromptAssemblerRichPromptTests : IDisposable
{
    private const string Dm = "discord-dm";
    private const string CompactIndex = "- Health: gym programme, rest timers";
    private readonly IMemoryIndexStore indexStore = Substitute.For<IMemoryIndexStore>();
    private readonly FakeRichPromptSource source = new();
    private readonly RichPromptGeneration generation = new();
    private readonly RichPromptSnapshot snapshot;
    private bool richOn = true;
    private bool memoryEnabled = true;

    public PromptAssemblerRichPromptTests()
    {
        this.indexStore.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>())
            .Returns(new MemoryIndexVersion(2, CompactIndex, "fp", 2, DateTimeOffset.UnixEpoch, MemoryIndexSources.Nightly));
        this.source.Memories.AddRange([new RichPromptMemory("gym", "Gym plan"), new RichPromptMemory("food", "Coffee habits")]);
        this.source.Skills.Add(new RichPromptSkill("focus", "Turn off notifications."));
        this.snapshot = new RichPromptSnapshot(this.source, this.generation, new FakeTimeProvider(DateTimeOffset.UnixEpoch), TimeZoneInfo.Utc, NullLogger<RichPromptSnapshot>.Instance);
    }

    public void Dispose() => this.snapshot.Dispose();

    private static bool IsPrivate(string? channelId) => channelId is Dm or "webchat-default";

    private PromptAssembler Assembler()
    {
        var modelProvider = Substitute.For<IModelProvider>();
        modelProvider.ContextWindow.Returns(128_000);
        modelProvider.DefaultModel.Returns("test-model");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        return new PromptAssembler(
            () => "You are a test.",
            modelProvider,
            imageAging,
            NullLogger<PromptAssembler>.Instance,
            memoryNote: () => this.memoryEnabled,
            memoryIndex: new MemoryIndexSection(this.indexStore, IsPrivate, NullLogger<MemoryIndexSection>.Instance),
            richPrompt: new RichSystemPromptSection(this.snapshot, () => this.richOn, IsPrivate));
    }

    private async Task<string> SystemAsync(string? channelId, string? suffix = null)
    {
        using var session = new AgentSession("conv-1") { SystemPromptSuffix = suffix };
        return (await this.Assembler().BuildPromptAsync(session, CancellationToken.None, channelId))[0].Content!;
    }

    private async Task<string> ComposedAsync(bool includeTitles) => (await this.snapshot.GetAsync(CancellationToken.None))!.Compose(includeTitles);

    [Fact]
    public async Task SwitchOn_PrivateChannel_AppendsTitlesAndSkills_InsteadOfTheCompactIndex()
    {
        var system = await this.SystemAsync(Dm);

        Assert.EndsWith("\n\n" + await this.ComposedAsync(includeTitles: true), system, StringComparison.Ordinal);
        Assert.Contains("<memory_titles>\n- food (1): Coffee habits\n- gym (1): Gym plan\n</memory_titles>\n\n## Skills (full text)\n" + RichPromptRenderer.SkillsIntro + "<skills_reference>\n### focus\nTurn off notifications.\n</skills_reference>", system, StringComparison.Ordinal);
        Assert.Contains(MemorySources.MemorySection + MemorySources.TruthfulnessRule, system, StringComparison.Ordinal);
        Assert.DoesNotContain(MemoryIndexRenderer.Heading, system, StringComparison.Ordinal);
        await this.indexStore.DidNotReceive().GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("discord-guild")]
    [InlineData("some-unknown-channel")]
    [InlineData(null)]
    public async Task SwitchOn_GuildAndUnknownChannels_GetTodaysPrompt_AndNothingIsListed(string? channelId)
    {
        var system = await this.SystemAsync(channelId);

        Assert.DoesNotContain(RichPromptRenderer.TitlesHeading, system, StringComparison.Ordinal);
        Assert.DoesNotContain(RichPromptText.SkillsHeading, system, StringComparison.Ordinal);
        Assert.Equal(0, this.source.ListCalls);
    }

    [Fact]
    public async Task SwitchOff_KeepsTodaysPrompt_WithTheCompactIndex()
    {
        this.richOn = false;

        var system = await this.SystemAsync(Dm);

        Assert.Contains(MemorySources.MemorySection + MemoryIndexRenderer.Render(CompactIndex) + MemorySources.TruthfulnessRule, system, StringComparison.Ordinal);
        Assert.DoesNotContain(RichPromptRenderer.TitlesHeading, system, StringComparison.Ordinal);
        Assert.Equal(0, this.source.ListCalls);
    }

    [Fact]
    public async Task MemoryDisabled_AddsOnlyTheSkills()
    {
        this.memoryEnabled = false;

        var system = await this.SystemAsync(Dm);

        Assert.EndsWith("\n\n" + await this.ComposedAsync(includeTitles: false), system, StringComparison.Ordinal);
        Assert.DoesNotContain("<memory_titles>", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SystemPrompt_IsByteStableAcrossTurns_UntilTheSnapshotIsInvalidated()
    {
        var first = await this.SystemAsync(Dm);
        this.source.Memories.RemoveAt(0);

        var second = await this.SystemAsync(Dm);
        this.generation.Invalidate(RichPromptRefreshReasons.MemoryDelete);
        var third = await this.SystemAsync(Dm);

        Assert.Equal(first, second);
        Assert.Contains("Gym plan", second, StringComparison.Ordinal);
        Assert.DoesNotContain("Gym plan", third, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SessionSuffix_StaysLast()
    {
        var system = await this.SystemAsync(Dm, suffix: "FRAMING");

        Assert.EndsWith(await this.ComposedAsync(includeTitles: true) + "\n\nFRAMING", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SnapshotUnavailable_FallsBackToTodaysPrompt()
    {
        this.source.Failure = new IOException("memory.db locked");

        var system = await this.SystemAsync(Dm);

        Assert.Contains(MemoryIndexRenderer.Render(CompactIndex), system, StringComparison.Ordinal);
        Assert.DoesNotContain(RichPromptRenderer.TitlesHeading, system, StringComparison.Ordinal);
    }
}
