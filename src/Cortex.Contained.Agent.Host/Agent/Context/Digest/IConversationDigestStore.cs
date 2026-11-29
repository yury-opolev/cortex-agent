namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>Durable storage of <see cref="ConversationDigest"/>s (implemented by <c>MessageStore</c>).</summary>
public interface IConversationDigestStore
{
    /// <summary>The digest of <paramref name="conversationId"/>, or null. Waits for the storage key like any history read.</summary>
    Task<ConversationDigest?> GetDigestAsync(string conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="digest"/> when the stored version equals <paramref name="expectedVersion"/>
    /// (0 = no row yet). <paramref name="digest"/>.Version must be <paramref name="expectedVersion"/> + 1.
    /// Returns false on a version conflict (nothing written).
    /// </summary>
    Task<bool> TryWriteDigestAsync(ConversationDigest digest, int expectedVersion, CancellationToken cancellationToken);

    /// <summary>Deletes the digest of <paramref name="conversationId"/>; true when one existed.</summary>
    Task<bool> DeleteDigestAsync(string conversationId, CancellationToken cancellationToken);

    /// <summary>Deletes every digest; returns how many.</summary>
    Task<int> DeleteAllDigestsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The committed purge generation. A compaction compares it before and after its merge and discards the
    /// merge when a purge ran meanwhile (a digest written after a purge could resurrect erased text).
    /// </summary>
    Task<long> ReadPurgeGenerationAsync(CancellationToken cancellationToken);

    /// <summary>True once <see cref="SetMetaFlagAsync"/> ran for <paramref name="key"/>.</summary>
    Task<bool> IsMetaFlagSetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Sets a one-time flag (e.g. a migration marker).</summary>
    Task SetMetaFlagAsync(string key, CancellationToken cancellationToken);
}
