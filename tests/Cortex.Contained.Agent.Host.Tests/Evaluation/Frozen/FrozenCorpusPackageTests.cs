using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Frozen;
using Cortex.Contained.Agent.Host.History.Evaluation;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Frozen;

/// <summary>Export from an encrypted install, import elsewhere (here: a plaintext install), hashes verified.</summary>
public sealed class FrozenCorpusPackageTests : IAsyncDisposable, IAsyncLifetime
{
    private const string Passphrase = "correct horse battery staple";

    private readonly string root = Path.Combine(Path.GetTempPath(), $"package-{Guid.NewGuid():N}");
    private readonly EvalProtection protection = EvalProtection.Encrypted(EvalTestKeys.Ring());

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.root, recursive: true); } catch (IOException) { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    private async Task<(FrozenCorpusStore Store, FrozenCorpusManifest Manifest)> FreezeAsync()
    {
        var state = Path.Combine(this.root, "state");
        var sources = await FrozenCorpusBuilderTests.SeedAsync(state, EvalTestKeys.Ring(), this.protection);
        var store = new FrozenCorpusStore(Path.Combine(state, "eval"));
        var result = await FrozenCorpusBuilder.FreezeAsync(sources, store, this.protection, TimeProvider.System, CancellationToken.None);
        return (store, result.Manifest!);
    }

    [Fact]
    public async Task ExportThenImportElsewhere_SameSanitisedCorpusDatasetsAndRegistration()
    {
        var (store, manifest) = await this.FreezeAsync();

        var package = FrozenCorpusPackage.Export(store, manifest.Version, this.protection, Passphrase, TimeProvider.System);

        Assert.Equal("cortex-eval-corpus-v1.cxpkg", package.FileName);
        Assert.Equal(package.Sha256, store.Read("v1")!.PackageSha256);
        Assert.DoesNotContain("Person", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(package.Path)), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(store.PackagesDirectory, "*.tmp"));

        var elsewhere = new FrozenCorpusStore(Path.Combine(this.root, "elsewhere", "eval"));
        var imported = FrozenCorpusPackage.Import(elsewhere, package.Path, EvalProtection.Plaintext, Passphrase);

        Assert.True(imported.Imported);
        var directory = elsewhere.DirectoryOf("v1");
        Assert.Equal(manifest.Files[FrozenCorpusBuilder.MessagesDigestKey], FrozenCorpusBuilder.MessagesDigest(Path.Combine(directory, "messages.db"), null));
        var history = new EvalWorkspace(Path.Combine(directory, "history"));
        history.VerifyRegistration();
        var original = new EvalWorkspace(Path.Combine(store.DirectoryOf("v1"), "history"), this.protection).ReadDataset();
        Assert.Equal(original.Select(EvalDataset.ToLine), history.ReadDataset().Select(EvalDataset.ToLine));
        Assert.False(File.Exists(Path.Combine(directory, FrozenCorpusBuilder.SecretFileName)));
    }

    [Fact]
    public async Task Import_WrongPassphraseOrExistingVersion_RefusedAndNothingLeftBehind()
    {
        var (store, manifest) = await this.FreezeAsync();
        var package = FrozenCorpusPackage.Export(store, manifest.Version, this.protection, Passphrase, TimeProvider.System);
        var elsewhere = new FrozenCorpusStore(Path.Combine(this.root, "elsewhere", "eval"));

        Assert.Throws<InvalidDataException>(() => FrozenCorpusPackage.Import(elsewhere, package.Path, EvalProtection.Plaintext, "another passphrase"));
        Assert.Empty(Directory.EnumerateDirectories(elsewhere.Root));
        Assert.Throws<InvalidOperationException>(() => FrozenCorpusPackage.Import(store, package.Path, this.protection, Passphrase));
    }

    [Fact]
    public async Task Import_VersionStillWaitingForOffsiteDeletion_Refused()
    {
        var (store, manifest) = await this.FreezeAsync();
        var package = FrozenCorpusPackage.Export(store, manifest.Version, this.protection, Passphrase, TimeProvider.System);
        var kept = Path.Combine(this.root, "kept.cxpkg");
        File.Copy(package.Path, kept);
        Assert.True(store.Destroy("v1", DateTimeOffset.UtcNow));

        var error = Assert.Throws<InvalidOperationException>(() => FrozenCorpusPackage.Import(store, kept, this.protection, Passphrase));

        Assert.Contains("off-machine", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(store.DirectoryOf("v1")));
        Assert.Empty(Directory.EnumerateDirectories(store.Root));
    }

    [Fact]
    public async Task Import_CorpusRangeOverlapsACompletedPurge_RefusedEvenAfterTheDeletionWasAcknowledged()
    {
        var (store, manifest) = await this.FreezeAsync();
        var package = FrozenCorpusPackage.Export(store, manifest.Version, this.protection, Passphrase, TimeProvider.System);
        var kept = Path.Combine(this.root, "kept.cxpkg");
        File.Copy(package.Path, kept);
        store.RecordPurge(null, manifest.CorpusTo, DateTimeOffset.UtcNow);
        Assert.True(store.Destroy("v1", DateTimeOffset.UtcNow));
        Assert.True(store.AcknowledgeDeletion("v1"));

        var error = Assert.Throws<InvalidOperationException>(() => FrozenCorpusPackage.Import(store, kept, this.protection, Passphrase));

        Assert.Contains("deletion", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(store.Root));
    }

    [Fact]
    public async Task Import_PurgeBeforeTheCorpusRange_Allowed()
    {
        var (store, manifest) = await this.FreezeAsync();
        var package = FrozenCorpusPackage.Export(store, manifest.Version, this.protection, Passphrase, TimeProvider.System);
        var kept = Path.Combine(this.root, "kept.cxpkg");
        File.Copy(package.Path, kept);
        store.RecordPurge(manifest.CorpusFrom.AddYears(-2), manifest.CorpusFrom.AddYears(-1), DateTimeOffset.UtcNow);
        Assert.True(store.Destroy("v1", DateTimeOffset.UtcNow));
        Assert.True(store.AcknowledgeDeletion("v1"));

        Assert.True(FrozenCorpusPackage.Import(store, kept, this.protection, Passphrase).Imported);
    }

    [Fact]
    public async Task Destroy_ImportedVersion_QueuedForOffsiteDeletionLikeAnExportedOne()
    {
        var (store, manifest) = await this.FreezeAsync();
        var package = FrozenCorpusPackage.Export(store, manifest.Version, this.protection, Passphrase, TimeProvider.System);
        var elsewhere = new FrozenCorpusStore(Path.Combine(this.root, "elsewhere", "eval"));
        FrozenCorpusPackage.Import(elsewhere, package.Path, EvalProtection.Plaintext, Passphrase);

        Assert.True(elsewhere.Destroy("v1", DateTimeOffset.UtcNow));

        var pending = Assert.Single(elsewhere.PendingDeletions());
        Assert.Equal(("v1", "cortex-eval-corpus-v1.cxpkg"), (pending.Version, pending.PackageFileName));
    }
}
