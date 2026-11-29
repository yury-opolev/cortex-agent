namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>
/// Process-local <see cref="IConversationDigestStore"/>: the default when no durable store is wired
/// (tests, minimal runtimes). Same optimistic-version semantics as the SQLite store.
/// </summary>
public sealed class InMemoryConversationDigestStore : IConversationDigestStore
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, ConversationDigest> digests = new(StringComparer.Ordinal);
    private readonly HashSet<string> flags = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<ConversationDigest?> GetDigestAsync(string conversationId, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            return Task.FromResult(this.digests.GetValueOrDefault(conversationId));
        }
    }

    /// <inheritdoc />
    public Task<bool> TryWriteDigestAsync(ConversationDigest digest, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        if (digest.Version != expectedVersion + 1)
        {
            throw new ArgumentException("A digest write must advance the version by exactly one.", nameof(digest));
        }

        lock (this.gate)
        {
            var current = this.digests.GetValueOrDefault(digest.ConversationId)?.Version ?? 0;
            if (current != expectedVersion)
            {
                return Task.FromResult(false);
            }

            this.digests[digest.ConversationId] = digest;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<bool> DeleteDigestAsync(string conversationId, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            return Task.FromResult(this.digests.Remove(conversationId));
        }
    }

    /// <inheritdoc />
    public Task<int> DeleteAllDigestsAsync(CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            var count = this.digests.Count;
            this.digests.Clear();
            return Task.FromResult(count);
        }
    }

    /// <inheritdoc />
    public Task<long> ReadPurgeGenerationAsync(CancellationToken cancellationToken) => Task.FromResult(0L);

    /// <inheritdoc />
    public Task<bool> IsMetaFlagSetAsync(string key, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            return Task.FromResult(this.flags.Contains(key));
        }
    }

    /// <inheritdoc />
    public Task SetMetaFlagAsync(string key, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            this.flags.Add(key);
            return Task.CompletedTask;
        }
    }
}
