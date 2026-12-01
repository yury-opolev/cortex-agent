using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Tools;

/// <summary>memory_ingest / memory_update record the current turn's user message as a source.</summary>
public sealed class MemoryWriteToolSourcesTests : IDisposable
{
    private static readonly ToolExecutionContext Context = new() { ConversationId = "conv", ChannelId = "ch" };

    private readonly IMemoryService memories = Substitute.For<IMemoryService>();
    private readonly MemoryConsolidationService consolidation;

    public MemoryWriteToolSourcesTests()
    {
        this.consolidation = new MemoryConsolidationService(Substitute.For<ILlmClient>(), this.memories, NullLogger<MemoryConsolidationService>.Instance);
        this.memories.FindSimilarAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<CancellationToken>()).Returns(new List<SearchResult>());
        this.memories.IngestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<bool>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new IngestResult { Success = true, MemoryId = "new-id" });
        this.memories.GetAsync("m1", Arg.Any<CancellationToken>())
            .Returns(new MemoryResult { MemoryId = "m1", Content = "invented", Sources = ["msg:3"] });
        this.memories.UpdateAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new MemoryResult { MemoryId = "m1", Content = "invented" });
    }

    public void Dispose() => this.consolidation.Dispose();

    [Fact]
    public async Task MemoryIngest_UserTurn_RecordsTurnMessage()
    {
        using (TurnFrom(42))
        {
            await this.IngestTool().ExecuteAsync("""{"content":"An invented fact"}""", Context, CancellationToken.None);
        }

        await this.memories.Received(1).IngestAsync(
            "An invented fact", Arg.Any<string?>(), Arg.Any<List<string>?>(), true, Sources("msg:42"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MemoryIngest_NoUserTurn_RecordsNothing()
    {
        using (RunScope.Begin(RunProvenance.ForSubagent("task-1")))
        {
            await this.IngestTool().ExecuteAsync("""{"content":"An invented fact"}""", Context, CancellationToken.None);
        }

        await this.memories.Received(1).IngestAsync(
            "An invented fact", Arg.Any<string?>(), Arg.Any<List<string>?>(), true, Sources(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MemoryUpdate_UserTurn_AddsTurnMessageAtomically()
    {
        using (TurnFrom(42))
        {
            await new MemoryUpdateTool(this.memories, Substitute.For<IEmbeddingService>())
                .ExecuteAsync("""{"id":"m1","title":"Invented title"}""", Context, CancellationToken.None);
        }

        Received.InOrder(() =>
        {
            this.memories.UpdateAsync("m1", null, "Invented title", null, null, Arg.Any<CancellationToken>());
            this.memories.AddSourcesAsync("m1", Arg.Is<IReadOnlyCollection<string>>(s => s.Single() == "msg:42"), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task MemoryUpdate_NoUserTurn_KeepsSources()
    {
        await new MemoryUpdateTool(this.memories, Substitute.For<IEmbeddingService>())
            .ExecuteAsync("""{"id":"m1","title":"Invented title"}""", Context, CancellationToken.None);

        await this.memories.Received(1).UpdateAsync("m1", null, "Invented title", null, null, Arg.Any<CancellationToken>());
        await this.memories.DidNotReceiveWithAnyArgs().AddSourcesAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task MemoryIngest_RunWithOwnerMessageAndEvidence_RecordsBoth()
    {
        using (TurnFrom(42))
        {
            RunScope.Current!.Evidence.Add("ev_a");
            RunScope.Current.Evidence.Add("ev_b");
            await this.IngestTool().ExecuteAsync("""{"content":"An invented fact"}""", Context, CancellationToken.None);
        }

        await this.memories.Received(1).IngestAsync(
            "An invented fact", Arg.Any<string?>(), Arg.Any<List<string>?>(), true, Sources("ev_a", "ev_b", "msg:42"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MemoryUpdate_ScheduledRunWithEvidence_AddsEvidenceSources()
    {
        using (RunScope.Begin(new RunProvenance("run_s", AuthorKinds.ScheduledTask, "t1", "ch", null)))
        {
            RunScope.Current!.Evidence.Add("ev_a");
            await new MemoryUpdateTool(this.memories, Substitute.For<IEmbeddingService>())
                .ExecuteAsync("""{"id":"m1","title":"Invented title"}""", Context, CancellationToken.None);
        }

        await this.memories.Received(1).AddSourcesAsync(
            "m1", Arg.Is<IReadOnlyCollection<string>>(s => s.Single() == "ev_a"), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
    }

    private static IDisposable TurnFrom(long rowId) =>
        RunScope.Begin(new RunProvenance("run_1", AuthorKinds.Main, null, "ch", null) { UserMessageRowId = rowId });

    private static IReadOnlyList<string>? Sources(params string[] expected) =>
        Arg.Is<IReadOnlyList<string>?>(s => s != null && s.SequenceEqual(expected));

    private MemoryIngestTool IngestTool()
    {
        var models = Substitute.For<IModelProvider>();
        models.MemoryModel.Returns("model");
        return new MemoryIngestTool(this.consolidation, Substitute.For<IEmbeddingService>(), models);
    }
}
