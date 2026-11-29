using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary>
/// Hosted service that starts and stops the <see cref="AgentRuntime"/> consumer loop.
/// On startup, restores session state from a snapshot file (if present).
/// On shutdown, saves all active sessions to the snapshot file for resilient restart.
/// With encryption at rest the snapshot is written encrypted (never in plaintext: without the key it is
/// skipped), and an encrypted snapshot is restored once the Bridge has pushed the key — the consumer loop
/// starts after that restore so restored history always precedes new messages.
/// </summary>
internal sealed partial class AgentProcessingService : IHostedService, IDisposable
{
    private readonly IAgentRuntime runtime;
    private readonly AgentSessionStore sessionStore;
    private readonly string stateDir;
    private readonly ILogger<AgentProcessingService> logger;
    private readonly StorageEncryptionContext? encryption;
    private readonly StorageKeyRing? keys;
    private readonly TimeSpan keyWait;
    private readonly DigestMigration? digestMigration;
    private readonly CancellationTokenSource stopping = new();
    private Task deferredStart = Task.CompletedTask;
    private Task lateRestore = Task.CompletedTask;
    private Task digestMigrationTask = Task.CompletedTask;

    public AgentProcessingService(
        IAgentRuntime runtime,
        AgentSessionStore sessionStore,
        string stateDir,
        ILogger<AgentProcessingService> logger,
        StorageEncryptionContext? encryption = null,
        StorageKeyRing? keys = null,
        TimeSpan? keyWait = null,
        DigestMigration? digestMigration = null)
    {
        this.digestMigration = digestMigration;
        this.runtime = runtime;
        this.sessionStore = sessionStore;
        this.stateDir = stateDir;
        this.logger = logger;
        this.encryption = encryption;
        this.keys = keys;
        this.keyWait = keyWait ?? TimeSpan.FromSeconds(120);
    }

    /// <summary>The deferred restore-then-start of an encrypted snapshot (completed when there is none).</summary>
    internal Task DeferredStart => this.deferredStart;

    /// <summary>The restore of a snapshot whose key arrived after the wait (completed when none is pending).</summary>
    internal Task LateRestore => this.lateRestore;

    /// <summary>The background digest migration (completed when none ran).</summary>
    internal Task DigestMigrationTask => this.digestMigrationTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (this.keys is not null && SessionSnapshotSerializer.IsEncrypted(this.stateDir))
        {
            this.deferredStart = Task.Run(() => this.RestoreEncryptedThenStartAsync(this.stopping.Token), CancellationToken.None);
            return Task.CompletedTask;
        }

        // Restore sessions from snapshot before starting the consumer loop.
        // If restore fails or no snapshot exists, sessions start empty and
        // the Bridge will re-seed them from MessageStore.
        var restored = SessionSnapshotSerializer.TryRestore(this.sessionStore, this.stateDir, this.logger);
        if (restored > 0)
        {
            this.LogSessionsRestored(restored);
        }

        this.StartDigestMigration();

        return this.runtime.StartProcessingAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await this.stopping.CancelAsync().ConfigureAwait(false);
        await this.deferredStart.ConfigureAwait(false);
        await this.lateRestore.ConfigureAwait(false);
        await this.digestMigrationTask.ConfigureAwait(false);

        // Stop processing first — drains in-flight work so sessions are in a clean state.
        await this.runtime.StopProcessingAsync(cancellationToken).ConfigureAwait(false);

        // Save all active sessions to disk for restoration on next startup.
        var snapshot = SessionSnapshotSerializer.CaptureSnapshot(this.sessionStore);
        if (snapshot.Sessions.Count == 0)
        {
            return;
        }

        StorageFileCipher? cipher = null;
        if (this.encryption?.ProtectsNewWrites == true)
        {
            if (this.keys is not { IsAvailable: true })
            {
                this.LogSnapshotSkipped(snapshot.Sessions.Count);
                return;
            }

            cipher = new StorageFileCipher(this.keys.KeyFor(SessionSnapshotSerializer.Purpose), SessionSnapshotSerializer.Purpose);
        }

        await SessionSnapshotSerializer.SaveAsync(snapshot, this.stateDir, this.logger, cipher).ConfigureAwait(false);
    }

    public void Dispose() => this.stopping.Dispose();

    private async Task RestoreEncryptedThenStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var key = await this.keys!.WaitForKeyAsync(SessionSnapshotSerializer.Purpose, this.keyWait, cancellationToken).ConfigureAwait(false);
            var restored = SessionSnapshotSerializer.RestoreUnrestored(
                this.sessionStore, this.stateDir, this.logger, new StorageFileCipher(key, SessionSnapshotSerializer.Purpose));
            if (restored > 0)
            {
                this.LogSessionsRestored(restored);
            }

            this.StartDigestMigration();
        }
        catch (TimeoutException)
        {
            this.LogSnapshotRestoreDeferred();
            this.lateRestore = Task.Run(() => this.RestoreWhenKeyArrivesAsync(this.stopping.Token), CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await this.runtime.StartProcessingAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RestoreWhenKeyArrivesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await this.keys!.WhenAvailableAsync(cancellationToken).ConfigureAwait(false);
            var cipher = new StorageFileCipher(this.keys.KeyFor(SessionSnapshotSerializer.Purpose), SessionSnapshotSerializer.Purpose);
            var restored = SessionSnapshotSerializer.RestoreUnrestored(this.sessionStore, this.stateDir, this.logger, cipher);
            if (restored > 0)
            {
                this.LogSessionsRestoredLate(restored);
            }

            this.StartDigestMigration();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Runs after a restore that actually happened; never blocks startup (it waits for the storage key itself).
    private void StartDigestMigration()
    {
        if (this.digestMigration is null)
        {
            return;
        }

        this.digestMigrationTask = Task.Run(() => this.RunDigestMigrationAsync(this.stopping.Token), CancellationToken.None);
    }

    private async Task RunDigestMigrationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await this.digestMigration!.RunAsync(this.sessionStore.GetAll(), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogDigestMigrationFailed(ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Digest migration failed: {ErrorType}; legacy summaries stay in history and are evicted normally")]
    private partial void LogDigestMigrationFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored {Count} sessions from snapshot")]
    private partial void LogSessionsRestored(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "The storage key arrived late: restored {Count} sessions from the kept snapshot into sessions that did not exist yet")]
    private partial void LogSessionsRestoredLate(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session snapshot of {Count} sessions not saved: encryption at rest is on and the storage key is not available")]
    private partial void LogSnapshotSkipped(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Encrypted session snapshot not restored yet: the storage key did not arrive in time; processing starts without it and the snapshot is kept until the key arrives")]
    private partial void LogSnapshotRestoreDeferred();
}
