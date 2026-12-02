using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>The static <c>## Memory</c> section: present while memory is enabled, right before the truthfulness rule, cache-stable.</summary>
public sealed class PromptAssemblerMemorySectionTests
{
    private static PromptAssembler NewAssembler(Func<bool>? memoryNote)
    {
        var modelProvider = Substitute.For<IModelProvider>();
        modelProvider.ContextWindow.Returns(128_000);
        modelProvider.DefaultModel.Returns("test-model");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        return new PromptAssembler(() => "You are a test.", modelProvider, imageAging, NullLogger<PromptAssembler>.Instance, memoryNote: memoryNote);
    }

    [Fact]
    public async Task MemoryEnabled_PutsTheSectionRightBeforeTheTruthfulnessRule()
    {
        using var session = new AgentSession("conv-1");

        var system = (await NewAssembler(() => true).BuildPromptAsync(session, CancellationToken.None))[0].Content!;

        Assert.Contains(MemorySources.MemorySection + MemorySources.TruthfulnessRule, system, StringComparison.Ordinal);
        Assert.Contains("Look it up with `memory_search` whenever what you know about the owner could matter", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemoryEnabled_SystemPromptIsByteStableAcrossTurns()
    {
        using var session = new AgentSession("conv-1");
        var assembler = NewAssembler(() => true);
        var first = (await assembler.BuildPromptAsync(session, CancellationToken.None))[0].Content;
        session.AddMessage(new LlmMessage { Role = "user", Content = "What do I usually eat on Fridays?" });

        var second = (await assembler.BuildPromptAsync(session, CancellationToken.None))[0].Content;

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task MemoryDisabled_OmitsTheSection_AndKeepsTheTruthfulnessRule()
    {
        using var session = new AgentSession("conv-1");

        var system = (await NewAssembler(() => false).BuildPromptAsync(session, CancellationToken.None))[0].Content!;

        Assert.DoesNotContain("## Memory\n", system, StringComparison.Ordinal);
        Assert.EndsWith(MemorySources.TruthfulnessRule, system, StringComparison.Ordinal);
    }
}
