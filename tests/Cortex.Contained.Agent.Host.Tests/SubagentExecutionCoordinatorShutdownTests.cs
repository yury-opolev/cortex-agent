using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

/// <summary>
/// Covers coordinator shutdown when stop and disposal interleave.
/// <para>
/// A hosted service does not get to assume that <see cref="IHostedService.StopAsync"/> runs before
/// <see cref="IDisposable.Dispose"/>, or that either runs once. Under
/// <c>WebApplicationFactory</c> teardown they overlap, and <c>StopAsync</c> called
/// <c>Cancel()</c> on a source <c>Dispose</c> had already disposed. The resulting
/// <see cref="ObjectDisposedException"/> propagated out of <c>Host.StopAsync</c>, which aborts the
/// remaining shutdown steps — so in-flight runners were left uncancelled and pending work
/// un-drained. In the integration suite it also failed the run with a non-zero exit code while
/// every test still reported as passed, which is how it stayed invisible.
/// </para>
/// </summary>
public sealed class SubagentExecutionCoordinatorShutdownTests : IDisposable
{
    private readonly TempDirectory temp = new("subagent-shutdown");
    private readonly SubagentSessionStore store;

    public SubagentExecutionCoordinatorShutdownTests()
    {
        this.store = new SubagentSessionStore(this.temp.Path, NullLogger<SubagentSessionStore>.Instance);
    }

    public void Dispose()
    {
        this.store.Dispose();
        this.temp.Dispose();
    }

    private SubagentExecutionCoordinator NewCoordinator()
    {
        var registry = new SubagentRunnerRegistry(2, NullLogger<SubagentRunnerRegistry>.Instance);
        var executor = Substitute.For<ISubagentExecutor>();
        var channel = new AgentMessageChannel();

        return new SubagentExecutionCoordinator(
            this.store,
            registry,
            executor,
            _ => new SubagentRunner(
                Substitute.For<ILlmClient>(),
                new ToolRegistry([], new ActiveChannelStore(), NullLogger<ToolRegistry>.Instance),
                10,
                NullLogger<SubagentRunner>.Instance),
            new SubagentMessageRouter(channel, registry, NullLogger<SubagentMessageRouter>.Instance),
            NullLogger<SubagentExecutionCoordinator>.Instance,
            TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task StopAsync_AfterDispose_DoesNotThrow()
    {
        // The container disposing the singleton before the host finishes stopping it is a real
        // ordering, not a contrived one — this is exactly what WebApplicationFactory teardown does.
        var coordinator = this.NewCoordinator();
        await coordinator.StartAsync(CancellationToken.None);

        coordinator.Dispose();

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopAsync_CalledTwice_DoesNotThrow()
    {
        var coordinator = this.NewCoordinator();
        await coordinator.StartAsync(CancellationToken.None);

        await coordinator.StopAsync(CancellationToken.None);
        await coordinator.StopAsync(CancellationToken.None);

        coordinator.Dispose();
    }

    [Fact]
    public async Task Dispose_CalledTwice_DoesNotThrow()
    {
        var coordinator = this.NewCoordinator();
        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.StopAsync(CancellationToken.None);

        coordinator.Dispose();
        coordinator.Dispose();
    }

    [Fact]
    public async Task StopAsync_WithoutStart_DoesNotThrow()
    {
        // Shutdown can run after a startup failure, before StartAsync ever created the source.
        var coordinator = this.NewCoordinator();

        await coordinator.StopAsync(CancellationToken.None);
        coordinator.Dispose();
    }
}
