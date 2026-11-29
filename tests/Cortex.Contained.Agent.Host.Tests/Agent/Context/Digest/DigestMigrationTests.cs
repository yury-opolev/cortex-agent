using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class DigestMigrationTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);

    private const string LegacyAtRest =
        "This session is being continued from a previous conversation that was compacted.\n"
        + "The summary below covers the earlier part of the conversation.\n\n"
        + "Summary:\n## Goal\nPlan the trip.\n\n## Completed actions\nBooked the hotel.\n\n"
        + "Continue from where the summary ends. Resume directly — do not acknowledge the\n"
        + "summary, do not recap what was happening, and do not repeat actions that the\n"
        + "summary describes as completed. Pick up the next task as if the break never happened.\n";

    private readonly InMemoryConversationDigestStore digests = new();
    private readonly AgentSessionStore sessions = ContextRuntimeHarness.Sessions();
    private readonly string dir = Path.Combine(Path.GetTempPath(), "digest-migration-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private DigestMigration Migration() =>
        new(this.digests, storage: null, new FakeTimeProvider(T0.AddDays(1)), NullLogger<DigestMigration>.Instance);

    private AgentSession LegacySession(string id)
    {
        var session = this.sessions.GetOrCreate(id);
        session.AddMessage(new LlmMessage { Role = "user", Content = LegacyAtRest, MessageType = LlmMessageType.CompactionSummary, Timestamp = T0 });
        session.AddMessage(new LlmMessage { Role = "user", Content = "next question" });
        return session;
    }

    [Theory]
    [InlineData(LegacyAtRest, "## Goal\nPlan the trip.\n\n## Completed actions\nBooked the hotel.")]
    [InlineData("Seeded handoff: we talked about the trip.", "Seeded handoff: we talked about the trip.")]
    public void UnwrapLegacySummary_StripsTheContinuationEnvelope(string legacy, string expected) =>
        Assert.Equal(expected, DigestMigration.UnwrapLegacySummary(legacy));

    [Fact]
    public async Task RunAsync_LegacySummaryHead_ImportsItAsVersionOneAndRemovesIt()
    {
        var session = this.LegacySession("conv-1");

        var migrated = await this.Migration().RunAsync(this.sessions.GetAll(), CancellationToken.None);

        Assert.Equal(1, migrated);
        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.Equal(1, digest!.Version);
        Assert.Equal(DigestSources.Migration, digest.Source);
        Assert.Null(digest.CoversFromTs);
        Assert.Equal(0, digest.MessageCount);
        Assert.StartsWith("## Goal", digest.Content, StringComparison.Ordinal);
        Assert.Equal(["next question"], session.GetHistory().Select(m => m.Content));
    }

    [Fact]
    public async Task RunAsync_CoverageEndsJustBeforeTheFirstMessageAfterTheSummary()
    {
        var session = this.sessions.GetOrCreate("conv-1");
        session.AddMessage(new LlmMessage { Role = "user", Content = LegacyAtRest, MessageType = LlmMessageType.CompactionSummary, Timestamp = T0 });
        session.AddMessage(new LlmMessage { Role = "user", Content = "later", Timestamp = T0.AddHours(3) });

        await this.Migration().RunAsync(this.sessions.GetAll(), CancellationToken.None);

        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.Equal(T0.AddHours(3) - TimeSpan.FromMilliseconds(1), digest!.CoversThroughTs);
    }

    [Fact]
    public async Task RunAsync_NothingAfterTheSummary_CoversUpToMigrationTime()
    {
        var session = this.sessions.GetOrCreate("conv-1");
        session.AddMessage(new LlmMessage { Role = "user", Content = LegacyAtRest, MessageType = LlmMessageType.CompactionSummary, Timestamp = T0 });

        await this.Migration().RunAsync(this.sessions.GetAll(), CancellationToken.None);

        Assert.Equal(T0.AddDays(1), (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.CoversThroughTs);
    }

    [Fact]
    public async Task RunAsync_MessagesAddedDuringTheRun_AreKept()
    {
        var store = Substitute.For<IConversationDigestStore>();
        var session = this.LegacySession("conv-1");
        store.IsMetaFlagSetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        store.GetDigestAsync("conv-1", Arg.Any<CancellationToken>()).Returns((ConversationDigest?)null);
        store.TryWriteDigestAsync(Arg.Any<ConversationDigest>(), 0, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                session.AddMessage(new LlmMessage { Role = "assistant", Content = "live reply" });
                return true;
            });
        var migration = new DigestMigration(store, storage: null, new FakeTimeProvider(T0.AddDays(1)), NullLogger<DigestMigration>.Instance);

        await migration.RunAsync(this.sessions.GetAll(), CancellationToken.None);

        Assert.Equal(["next question", "live reply"], session.GetHistory().Select(m => m.Content));
    }

    [Fact]
    public async Task RunAsync_SecondRun_DoesNothing()
    {
        await this.Migration().RunAsync(this.sessions.GetAll(), CancellationToken.None);
        this.LegacySession("conv-2");

        var migrated = await this.Migration().RunAsync(this.sessions.GetAll(), CancellationToken.None);

        Assert.Equal(0, migrated);
        Assert.Null(await this.digests.GetDigestAsync("conv-2", CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_ExistingDigest_LeavesTheSessionAlone()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);
        var session = this.LegacySession("conv-1");

        await this.Migration().RunAsync(this.sessions.GetAll(), CancellationToken.None);

        Assert.Equal(2, session.GetHistory().Count);
        Assert.Equal(DigestSources.Merge, (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.Source);
    }

    [Fact]
    public async Task ProcessingService_StartAsync_RunsTheMigrationAfterRestore()
    {
        Directory.CreateDirectory(this.dir);
        this.LegacySession("conv-1");
        var runtime = Substitute.For<IAgentRuntime>();
        using var service = new AgentProcessingService(
            runtime, this.sessions, this.dir, NullLogger<AgentProcessingService>.Instance, digestMigration: this.Migration());

        await service.StartAsync(CancellationToken.None);
        await service.DigestMigrationTask;

        Assert.NotNull(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
        await runtime.Received(1).StartProcessingAsync(Arg.Any<CancellationToken>());
    }
}
