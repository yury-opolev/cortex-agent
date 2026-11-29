using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Cortex.Contained.Contracts.SystemPrompt;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class PromptAssemblerStateTailTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "tail-prompt-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    internal static PromptAssembler NewAssembler(StateSnapshotBuilder? builder, OwnerClock? clock, SystemPromptStore? store = null)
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
            systemPromptStore: store,
            ownerClock: clock,
            stateSnapshots: builder);
    }

    internal static StateSnapshotBuilder Builder(StateSnapshotConfig? config = null, params IStateProjection[] projections) =>
        new(projections.Length == 0 ? [new ClockProjection()] : projections, StateTestKit.Options(config), new FakeTimeProvider(StateTestKit.Now), NullLogger<StateSnapshotBuilder>.Instance);

    [Fact]
    public async Task BuildPrompt_WithSnapshots_AppendsTheTailAsTheFinalUserItem_AndNeverStoresIt()
    {
        using var session = new AgentSession("conv-1");
        session.AddMessage(new LlmMessage { Role = "user", Content = "hi", Timestamp = StateTestKit.Now });

        var messages = await NewAssembler(Builder(), StateTestKit.Clock()).BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        var tail = messages[^1];
        Assert.Equal("user", tail.Role);
        Assert.Equal(LlmMessageType.StateTail, tail.MessageType);
        Assert.StartsWith("<state_snapshot source=\"system\" as_of=\"Sunday 29 November 2026, 14:40 (Europe/Paris, UTC+01:00)\">", tail.Content, StringComparison.Ordinal);
        Assert.Contains("channel: Discord (direct message) (discord-dm)", tail.Content, StringComparison.Ordinal);
        Assert.EndsWith("hi", messages[^2].Content, StringComparison.Ordinal);
        Assert.Single(session.GetHistory());
        Assert.DoesNotContain(session.GetHistory(), m => m.MessageType == LlmMessageType.StateTail);
    }

    [Fact]
    public async Task BuildPrompt_WithSnapshots_SystemPromptCarriesTheStaticNote()
    {
        using var session = new AgentSession("conv-1");

        var messages = await NewAssembler(Builder(), StateTestKit.Clock()).BuildPromptAsync(session, CancellationToken.None);

        Assert.Contains(StateTailRenderer.SystemPromptNote, messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPrompt_SnapshotsDisabled_AddsNoTailAndNoNote()
    {
        using var session = new AgentSession("conv-1");
        session.AddMessage(new LlmMessage { Role = "user", Content = "hi", Timestamp = StateTestKit.Now });

        var messages = await NewAssembler(Builder(new StateSnapshotConfig { Enabled = false }), StateTestKit.Clock())
            .BuildPromptAsync(session, CancellationToken.None);

        Assert.NotEqual(LlmMessageType.StateTail, messages[^1].MessageType);
        Assert.DoesNotContain(StateTailRenderer.SystemPromptNote, messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildPrompt_CustomTemplateWithDeprecatedPlaceholders_RendersLikeOneWithout()
    {
        Directory.CreateDirectory(this.dir);
        var plain = new SystemPromptStore(Path.Combine(this.dir, "plain.json"), NullLogger<SystemPromptStore>.Instance);
        var withDeprecated = new SystemPromptStore(Path.Combine(this.dir, "deprecated.json"), NullLogger<SystemPromptStore>.Instance);
        var config = SystemPromptDefaults.Create();
        Assert.True(plain.Write(config).IsValid);
        config.MainTemplate += "{{active_tasks}}{{active_plans}}";
        Assert.True(withDeprecated.Write(config).IsValid);
        using var session = new AgentSession("conv-1");

        var a = await NewAssembler(Builder(), StateTestKit.Clock(), plain).BuildPromptAsync(session, CancellationToken.None);
        var b = await NewAssembler(Builder(), StateTestKit.Clock(), withDeprecated).BuildPromptAsync(session, CancellationToken.None);

        Assert.Equal(a[0].Content, b[0].Content);
    }
}
