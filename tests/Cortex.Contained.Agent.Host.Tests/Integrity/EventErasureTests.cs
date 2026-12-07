using System.Text;
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Tests.History;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Integrity;

/// <summary>Byte-level erasure including the event log and the spill files its tool results reference.</summary>
[Trait("Category", "Integrity")]
[Collection("ToolOutputTruncator")]
public sealed class EventErasureTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly HistoryHarness h = new();
    private readonly string toolOutput;
    private readonly HistoryPurgeService purge;

    public EventErasureTests()
    {
        this.toolOutput = Path.Combine(this.h.Root, "tool-output");
        Directory.CreateDirectory(this.toolOutput);
        this.purge = new HistoryPurgeService(
            this.h.Store,
            this.h.Gate,
            this.h.Projector,
            [
                new IndexErasureStep(this.h.Projector),
                new MessagesWalErasureStep(this.h.Store),
                new ToolOutputErasureStep(this.toolOutput),
            ],
            this.h.Monitor,
            TimeProvider.System,
            NullLogger<HistoryPurgeService>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private bool AnyFileContains(string marker)
    {
        var needle = Encoding.UTF8.GetBytes(marker);
        return Directory.EnumerateFiles(this.h.Root, "*", SearchOption.AllDirectories).Any(file =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray().AsSpan().IndexOf(needle) >= 0;
        });
    }

    [Fact]
    public async Task ChannelPurge_ErasesMessagesEventDigestsAndReferencedSpillFiles()
    {
        await this.h.SayAsync("zqmsgmarker", 0, channel: "secret");
        var run = new RunProvenance("run_e", AuthorKinds.Main, null, "secret", null);
        await this.h.Store.AppendAsync(
            EventDraft.ForRun(EventTypes.ToolResult, run) with
            {
                Payload = new JsonObject { ["tool"] = "date_time", ["digest"] = "zqdigestmarker", ["spill"] = "20261121-secret.txt" },
            },
            CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(this.toolOutput, "20261121-secret.txt"), "zqspillmarker");
        await File.WriteAllTextAsync(Path.Combine(this.toolOutput, "20261121-other.txt"), "kept");
        await this.h.SayAsync("keep words", 0, channel: "other");
        await this.h.Projector.InitializeAsync(CancellationToken.None);
        await this.h.CatchUpAsync();
        Assert.True(this.AnyFileContains("zqdigestmarker"));

        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("secret", null), null, CancellationToken.None);

        Assert.True(result.ErasureComplete);
        Assert.False(this.AnyFileContains("zqmsgmarker"));
        Assert.False(this.AnyFileContains("zqdigestmarker"));
        Assert.False(this.AnyFileContains("zqspillmarker"));
        Assert.True(File.Exists(Path.Combine(this.toolOutput, "20261121-other.txt")));
        await IntegrityAssertions.AssertEventLogConsistentAsync(this.h.Store);
    }

    [Fact]
    public async Task ChannelPurge_ErasesTheOverlappingConversationDigest()
    {
        await this.h.SayAsync("first words", 0, channel: "secret");
        await this.h.Store.TryWriteDigestAsync(
            new ConversationDigest
            {
                ConversationId = "secret",
                ChannelId = "secret",
                Version = 1,
                Content = "zqdigestbodymarker",
                CoversFromTs = HistoryHarness.T0,
                CoversThroughTs = HistoryHarness.T0.AddMinutes(1),
                Source = DigestSources.Merge,
                UpdatedAt = HistoryHarness.T0.AddMinutes(2),
            },
            0,
            CancellationToken.None);
        await this.h.SayAsync("keep words", 0, channel: "other");
        await this.h.Projector.InitializeAsync(CancellationToken.None);
        await this.h.CatchUpAsync();
        Assert.True(this.AnyFileContains("zqdigestbodymarker"));

        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("secret", null), null, CancellationToken.None);

        Assert.True(result.ErasureComplete);
        Assert.Null(await this.h.Store.GetDigestAsync("secret", CancellationToken.None));
        Assert.False(this.AnyFileContains("zqdigestbodymarker"));
        await IntegrityAssertions.AssertEventLogConsistentAsync(this.h.Store);
    }

    [Fact]
    public async Task ChannelPurge_ErasesSpillFileOfLargeMcpResultRunThroughToolRegistry()
    {
        ToolOutputTruncator.Initialize(this.h.Root);
        var body = "zqmcpspillmarker " + string.Join('\n', Enumerable.Repeat("line of mcp output", ToolOutputTruncator.MaxLines + 10));
        var tool = Substitute.For<IAgentTool>();
        tool.Name.Returns("mcp__mail__read");
        tool.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok(body));
        var secrets = new KnownSecrets();
        secrets.Load(new LlmCredentials { Providers = [] });
        var registry = new ToolRegistry(
            [tool],
            new ActiveChannelStore(),
            NullLogger<ToolRegistry>.Instance,
            eventRecorder: new ToolEventRecorder(this.h.Store, new ToolEventPayloads(secrets), NullLogger<ToolEventRecorder>.Instance));
        using (RunScope.Begin(new RunProvenance("run_mcp", AuthorKinds.Main, null, "secret", null)))
        {
            await registry.ExecuteAsync(
                new LlmToolCall { Id = "c1", Name = "mcp__mail__read", Arguments = "{}" },
                new ToolExecutionContext { ConversationId = "secret", ChannelId = "secret" },
                CancellationToken.None);
        }

        Assert.True(this.AnyFileContains("zqmcpspillmarker"));
        await this.h.SayAsync("keep words", 0, channel: "other");
        await this.h.Projector.InitializeAsync(CancellationToken.None);
        await this.h.CatchUpAsync();

        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("secret", null), null, CancellationToken.None);

        Assert.True(result.ErasureComplete);
        Assert.False(this.AnyFileContains("zqmcpspillmarker"));
        Assert.Empty(Directory.EnumerateFiles(this.toolOutput));
    }

    [Fact]
    public async Task CorrectedMessage_PurgeErasesBothVersions()
    {
        var id = await this.h.SayAsync("spoken zqtailmarker", 0, channel: "voice", role: "assistant");
        await this.h.Store.UpdateContentAsync(id, "spoken…");
        await this.h.SayAsync("other", 0, channel: "other");
        await this.h.Projector.InitializeAsync(CancellationToken.None);
        await this.h.CatchUpAsync();

        await this.purge.PurgeAsync(new HistoryPurgeScope("voice", null), null, CancellationToken.None);

        Assert.False(this.AnyFileContains("zqtailmarker"));
        Assert.False(this.AnyFileContains("spoken"));
    }
}
