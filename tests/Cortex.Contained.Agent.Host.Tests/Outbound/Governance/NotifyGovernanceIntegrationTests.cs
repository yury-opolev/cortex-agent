using System.Text;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

[Trait("Category", "Integrity")]
public sealed class NotifyGovernanceIntegrationTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"notify-int-{Guid.NewGuid():N}");
    private readonly StorageKeyRing ring = new();

    public NotifyGovernanceIntegrationTests()
    {
        this.ring.Provide(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    private MessageStore Encrypted() =>
        new(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance, new MessageStoreEncryption(this.ring, TimeSpan.FromSeconds(5)));

    private static Outbox OutboxOver(MessageStore store, FakeOutboundTransport transport, FakeTimeProvider time) =>
        new(store, store, transport, static () => new OutboxOptions(), time, NullLogger<Outbox>.Instance);

    private bool AnyFileContains(string marker)
    {
        var needle = Encoding.UTF8.GetBytes(marker);
        foreach (var file in Directory.EnumerateFiles(this.dir))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            if (copy.ToArray().AsSpan().IndexOf(needle) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public async Task QueueThenRestartThenRelease_OneDigestRowAndNoPlaintextOnDisk()
    {
        var time = new FakeTimeProvider(NotifyTestKit.Winter(23));
        var transport = new FakeOutboundTransport();
        string queueId;
        await using (var store = this.Encrypted())
        {
            var governed = new GovernedOutbox(OutboxOver(store, transport, time), store, store, () => NotifySettings.Default, () => true, time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance);
            var queued = await governed.SendAsync(OutboxHarness.Proactive("k1", "zqnotifymarker rain"), CancellationToken.None);
            queueId = queued.QueueId!;
        }

        SqliteConnection.ClearAllPools();
        Assert.False(this.AnyFileContains("zqnotifymarker"));
        Assert.Empty(transport.Sent);

        time.SetUtcNow(NotifyTestKit.Winter(8, 5, day: 30));
        await using (var store = this.Encrypted())
        {
            using var releaser = new NotifyReleaser(store, store, OutboxOver(store, transport, time), () => NotifySettings.Default, time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance);

            var result = await releaser.ReleaseAsync(force: false, CancellationToken.None);

            Assert.Equal(1, result.Digested);
            Assert.Equal(OutboundKind.Digest, (await store.GetOutboxAsync(result.DigestOutboxId!, CancellationToken.None))!.Kind);
            Assert.Equal(NotifyQueueStates.Digested, (await store.GetNotificationAsync(queueId, CancellationToken.None))!.State);
        }

        var digest = Assert.Single(transport.Sent);
        Assert.Contains("zqnotifymarker rain", digest.Text, StringComparison.Ordinal);
    }
}
