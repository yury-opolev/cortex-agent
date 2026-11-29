using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class DigestRewriterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 3, 0, 0, TimeSpan.Zero);
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IEventQuery events = Substitute.For<IEventQuery>();
    private readonly InMemoryConversationDigestStore digests = new();
    private readonly List<EventRecord> updates = [];
    private int maxDigestChars = 8000;

    public DigestRewriterTests()
    {
        this.events.ListByTypesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(this.updates);
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });
    }

    private DigestRewriter Rewriter()
    {
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("test-model");
        return new DigestRewriter(this.digests, new DigestMerger(this.llm, models, TimeZoneInfo.Utc), this.events, () => this.maxDigestChars, new FakeTimeProvider(T0));
    }

    /// <summary>Adds a <c>digest_updated</c> event (call newest first, as the query returns them).</summary>
    private void Updated(string source, string conversationId = "conv-1") =>
        this.updates.Add(new EventRecord(
            this.updates.Count + 1,
            $"ev_{this.updates.Count + 1}",
            T0.AddHours(-this.updates.Count),
            EventTypes.DigestUpdated,
            AuthorKinds.System,
            null,
            conversationId,
            null,
            null,
            null,
            null,
            new JsonObject { ["conversationId"] = conversationId, ["source"] = source }));

    private Task<bool> StoreDigestAsync() => this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);

    [Fact]
    public async Task FiveMergesSinceTheLastRewrite_IsDue()
    {
        await this.StoreDigestAsync();
        for (var i = 0; i < 5; i++)
        {
            this.Updated(i == 2 ? DigestSources.Fallback : DigestSources.Merge);
        }

        Assert.True(await this.Rewriter().IsDueAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task MergesBeforeTheLastRewrite_DoNotCount()
    {
        await this.StoreDigestAsync();
        for (var i = 0; i < 4; i++)
        {
            this.Updated(DigestSources.Merge);
        }

        this.Updated(DigestSources.Rewrite);
        this.Updated(DigestSources.Merge);
        this.Updated(DigestSources.Merge);

        Assert.False(await this.Rewriter().IsDueAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task OtherConversationsMerges_DoNotCount()
    {
        await this.StoreDigestAsync();
        for (var i = 0; i < 5; i++)
        {
            this.Updated(DigestSources.Merge, conversationId: "conv-2");
        }

        Assert.False(await this.Rewriter().IsDueAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task LargeDigest_IsDueWithoutMerges()
    {
        await this.StoreDigestAsync();
        this.maxDigestChars = DigestTestContent.Valid.Length;

        Assert.True(await this.Rewriter().IsDueAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task NoDigest_IsNotDue()
    {
        Assert.False(await this.Rewriter().IsDueAsync("conv-1", CancellationToken.None));
        Assert.Equal(DigestRewriteOutcome.NoDigest, await this.Rewriter().RewriteAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task Rewrite_WritesTheNextVersionWithSourceRewrite()
    {
        await this.StoreDigestAsync();

        Assert.Equal(DigestRewriteOutcome.Rewritten, await this.Rewriter().RewriteAsync("conv-1", CancellationToken.None));

        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.Equal(2, digest!.Version);
        Assert.Equal(DigestSources.Rewrite, digest.Source);
        Assert.Equal(T0, digest.UpdatedAt);
    }

    [Fact]
    public async Task Rewrite_InvalidOutput_KeepsTheOldDigest()
    {
        await this.StoreDigestAsync();
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = "no headings" });

        Assert.Equal(DigestRewriteOutcome.Failed, await this.Rewriter().RewriteAsync("conv-1", CancellationToken.None));
        Assert.Equal(1, (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.Version);
    }
}
