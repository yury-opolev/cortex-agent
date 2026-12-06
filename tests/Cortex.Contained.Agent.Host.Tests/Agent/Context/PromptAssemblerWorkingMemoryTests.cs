using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Cortex.Contained.Agent.Host.Tests.WorkingMemory.WorkingMemoryTestKit;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class PromptAssemblerWorkingMemoryTests
{
    private readonly IWorkingMemoryStore store = Substitute.For<IWorkingMemoryStore>();
    private WorkingMemoryOptions options = MindOptions();

    public PromptAssemblerWorkingMemoryTests()
    {
        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>())
            .Returns(new WorkingMemoryVersion(3, [MindThread("wm_a", "Gym session", "Day B")], 1, 1, 1, Now.AddMinutes(-2)));
    }

    private PromptAssembler Assembler(StateSnapshotConfig? snapshotConfig = null)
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
            ownerClock: StateTestKit.Clock(),
            stateSnapshots: PromptAssemblerStateTailTests.Builder(snapshotConfig),
            workingMemory: new WorkingMemoryTail(this.store, () => this.options, NullLogger<WorkingMemoryTail>.Instance));
    }

    private static AgentSession Session()
    {
        var session = new AgentSession("discord-dm");
        session.AddMessage(new LlmMessage { Role = "user", Content = "hi", Timestamp = StateTestKit.Now });
        return session;
    }

    [Fact]
    public async Task BuildPrompt_PartAOn_TailHoldsItsOwnBlockFirstThenTheSnapshot()
    {
        using var session = Session();

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        var tail = messages[^1];
        Assert.Equal(LlmMessageType.StateTail, tail.MessageType);
        Assert.StartsWith("<working_memory source=\"your own running notes\" updated=\"14:38 (Europe/Paris)\">\n- Gym session", tail.Content, StringComparison.Ordinal);
        Assert.Contains("</working_memory>\n<state_snapshot source=\"system\"", tail.Content, StringComparison.Ordinal);
        Assert.Contains(WorkingMemoryRenderer.SystemPromptNote, messages[0].Content, StringComparison.Ordinal);
        Assert.Single(session.GetHistory());
    }

    [Fact]
    public async Task BuildPrompt_PartAOff_NoBlockAndNoNote()
    {
        this.options = MindOptions(o => o.Enabled = false);
        using var session = Session();

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        Assert.DoesNotContain("<working_memory", messages[^1].Content, StringComparison.Ordinal);
        Assert.DoesNotContain(WorkingMemoryRenderer.SystemPromptNote, messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPrompt_GuildChannel_NoBlock()
    {
        using var session = Session();

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None, "discord-guild");

        Assert.DoesNotContain("<working_memory", messages[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPrompt_SnapshotDisabled_WorkingMemoryRendersAlone()
    {
        using var session = Session();

        var messages = await this.Assembler(new StateSnapshotConfig { Enabled = false }).BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        var tail = messages[^1];
        Assert.Equal(LlmMessageType.StateTail, tail.MessageType);
        Assert.EndsWith("</working_memory>", tail.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("<state_snapshot", tail.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPrompt_TailPlacementBefore_PutsTheTailBeforeTheOwnersLatestMessage()
    {
        this.options = MindOptions(o => o.TailPlacement = TailPlacement.Before);
        using var session = Session();

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        Assert.Equal(LlmMessageType.StateTail, messages[^2].MessageType);
        Assert.EndsWith("hi", messages[^1].Content, StringComparison.Ordinal);
        Assert.Single(session.GetHistory());
    }

    [Fact]
    public async Task BuildPrompt_SameVersionAndClock_TailIsByteStable()
    {
        using var first = Session();
        using var second = Session();
        var assembler = this.Assembler();

        var a = await assembler.BuildPromptAsync(first, CancellationToken.None, "discord-dm");
        var b = await assembler.BuildPromptAsync(second, CancellationToken.None, "discord-dm");

        Assert.Equal(a[^1].Content, b[^1].Content);
    }
}
