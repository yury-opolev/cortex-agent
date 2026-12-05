using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayRunStoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "replay-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private sealed record Note(string Text, int Count);

    [Fact]
    public void WriteRead_Encrypted_RoundTripsAndTheFileIsSealed()
    {
        var store = new ReplayRunStore(this.dir, () => EvalProtection.Encrypted(EvalTestKeys.Ring()));

        store.Write(ReplayKinds.Generations, "p0001|S1@claude-opus-5.5", new Note("owner text", 3));

        Assert.Equal(new Note("owner text", 3), store.Read<Note>(ReplayKinds.Generations, "p0001|S1@claude-opus-5.5"));
        var file = Directory.GetFiles(Path.Combine(this.dir, ReplayKinds.Generations)).Single();
        Assert.True(StorageFileCipher.IsEncryptedFile(file));
        Assert.DoesNotContain("owner text", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public void FileName_KeysThatSanitiseAlike_StayDistinct()
    {
        Assert.NotEqual(ReplayRunStore.FileName("a|b"), ReplayRunStore.FileName("a_b"));
    }

    [Fact]
    public void ReadAll_ReturnsEveryRecordOfAKind_AndExistsSeesThem()
    {
        var store = new ReplayRunStore(this.dir, () => EvalProtection.Plaintext);
        store.Write(ReplayKinds.Hygiene, "x", new Note("x", 1));
        store.Write(ReplayKinds.Hygiene, "y", new Note("y", 2));

        Assert.Equal(2, store.ReadAll<Note>(ReplayKinds.Hygiene).Count);
        Assert.True(store.Exists(ReplayKinds.Hygiene, "x"));
        Assert.False(store.Exists(ReplayKinds.Hygiene, "z"));
        Assert.Empty(store.ReadAll<Note>(ReplayKinds.Judgements));
    }

    [Fact]
    public void State_WrittenAndReadBack_DeleteKindKeepsOthers()
    {
        var store = new ReplayRunStore(this.dir, () => EvalProtection.Plaintext);
        store.WriteState(new ReplayRunState { RunId = "r1", Status = ReplayRunStatuses.Confirmed, BudgetUsd = 50 });
        store.Write(ReplayKinds.Digests, "k", new Note("d", 1));
        store.Write(ReplayKinds.Sessions, "candidates", new Note("c", 1));

        store.Delete(ReplayKinds.Digests);

        Assert.Equal("r1", store.ReadState()!.RunId);
        Assert.Null(store.Read<Note>(ReplayKinds.Digests, "k"));
        Assert.NotNull(store.Read<Note>(ReplayKinds.Sessions, "candidates"));
    }
}
