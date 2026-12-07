using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Frozen;
using Cortex.Contained.Agent.Host.Memory.Evaluation;
using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Evaluation;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Frozen;

/// <summary>The eval-corpus job command end to end: freeze, export, record the upload, compare, delete.</summary>
public sealed class EvalCorpusCliTests : IAsyncDisposable, IAsyncLifetime
{
    private const string Passphrase = "correct horse battery staple";

    private readonly string root = Path.Combine(Path.GetTempPath(), $"eval-corpus-{Guid.NewGuid():N}");
    private readonly EvalProtection protection = EvalProtection.Encrypted(EvalTestKeys.Ring());

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.root, recursive: true); } catch (IOException) { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    private string State => Path.Combine(this.root, "state");

    private EvalCorpusContext Context(FreezeSources sources) => new(
        Path.Combine(this.State, "eval"), sources.MessagesDb, this.Live,
        sources.History.Directory, sources.MemoryWorkspace.Directory, TimeProvider.System);

    private MemoryMcpOptions Live => new()
    {
        DataDirectory = Path.Combine(this.State, "memory"),
        Ollama = new OllamaOptions { Dimensions = Cortex.Contained.Agent.Host.Tests.Memory.Evaluation.FakeMemoryEmbedder.Dimensions },
    };

    private async Task<(int Code, string Output)> RunAsync(FreezeSources sources, string? passphrase, params string[] args)
    {
        using var output = new StringWriter();
        var code = await EvalCorpusCli.RunAsync(new EvaluationRun(args, output, this.protection, passphrase), this.Context(sources), CancellationToken.None);
        return (code, output.ToString());
    }

    [Fact]
    public async Task Workflow_FreezeExportUploadCompareDelete()
    {
        var sources = await FrozenCorpusBuilderTests.SeedAsync(this.State, EvalTestKeys.Ring(), this.protection);

        Assert.Equal(0, (await this.RunAsync(sources, null, "freeze")).Code);
        Assert.Equal(2, (await this.RunAsync(sources, null, "export", "--version", "v1")).Code);
        var export = await this.RunAsync(sources, Passphrase, "export", "--version", "v1");
        Assert.Equal(0, export.Code);
        var sha = new FrozenCorpusStore(Path.Combine(this.State, "eval")).Read("v1")!.PackageSha256!;
        Assert.Contains(sha, export.Output, StringComparison.Ordinal);
        Assert.Equal(2, (await this.RunAsync(sources, null, "uploaded", "--version", "v1", "--content-id", "c1", "--sha256", new string('0', 64))).Code);
        Assert.Equal(0, (await this.RunAsync(sources, null, "uploaded", "--version", "v1", "--content-id", "c1", "--sha256", sha)).Code);

        using (var output = new StringWriter())
        {
            Assert.Equal(0, await FrozenCorpusRunTests.RunHistoryAsync(sources, this.protection, output, "holdout"));
            Assert.Equal(0, await FrozenCorpusRunTests.RunHistoryAsync(sources, this.protection, output, "holdout", "--corpus", "frozen:v1"));
        }

        var compare = await this.RunAsync(sources, null, "compare", "--version", "v1");
        Assert.Equal(0, compare.Code);
        Assert.Contains("| hybrid-rrf60 |", compare.Output, StringComparison.Ordinal);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(this.State, "eval", "compare"), "*.md"));

        var delete = await this.RunAsync(sources, null, "delete", "--version", "v1");
        Assert.Equal(0, delete.Code);
        Assert.Contains("cortex-eval-corpus-v1.cxpkg", delete.Output, StringComparison.Ordinal);
        var list = await this.RunAsync(sources, null, "list");
        Assert.Contains("PENDING off-machine deletion: v1", list.Output, StringComparison.Ordinal);
        Assert.Contains("contentId c1", list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Freeze_MemoriesMergedSinceLabelling_DropsTheirJudgmentsAndHoldoutCompareAndPackageUseThePrunedDataset()
    {
        var sources = await FrozenCorpusBuilderTests.SeedAsync(this.State, EvalTestKeys.Ring(), this.protection);
        await Cortex.Contained.Agent.Host.Tests.Memory.Evaluation.MemoryEvalCorpusTests.SeedEncryptedAsync(
            this.Live, EvalTestKeys.Ring(), ("mem-invoice", null, "Invoice was paid in March", ["finance"]), ("mem-train", "Trip", "Train trip on Friday", ["travel"]));
        static MemoryEvalQuery Query(string id, string category, params (string Memory, int Grade)[] judgments) => new()
        {
            Id = id, Text = "invoice paid", Category = category, ExpectAbstain = category == "abstention",
            Judgments = [.. judgments.Select(j => new MemoryJudgment(j.Memory, j.Grade))],
        };
        var pruned = Enumerable.Range(0, 20).Select(i => $"k{i:D3}").ToList();
        var dataset = Enumerable.Range(0, 280).Select(i => Query($"m{i:D3}", "lookup", ("mem-invoice", 2), ("mem-train", 0)))
            .Concat(Enumerable.Range(0, 5).Select(i => Query($"g{i:D3}", "lookup", ("mem-gone", 2), ("mem-invoice", 0))))
            .Concat(pruned.Select(id => Query(id, "lookup", ("mem-invoice", 2), ("mem-gone", 0))))
            .Append(Query("a001", "abstention", ("mem-gone", 0)))
            .Append(Query("u001", "multi", ("mem-invoice", 2), ("mem-train", 2)))
            .Append(Query("u002", "multi", ("mem-invoice", 2), ("mem-gone", 2)))
            .ToList();
        var memory = sources.MemoryWorkspace;
        Directory.CreateDirectory(memory.Directory);
        this.protection.WriteLines(memory.DatasetPath, dataset.Select(MemoryEvalDataset.ToLine));
        File.WriteAllText(memory.AnalysisPlanPath, "# plan");
        memory.WritePlan(new MemoryAblationPlan
        {
            Configs = [.. MemoryAblationGrid.Default().Where(c => c.Name is "dense" or "hybrid-rrf60")],
            Holdout = new MemoryHoldoutPlan { Config = "hybrid-rrf60" },
        });
        memory.Register();

        var freeze = await this.RunAsync(sources, null, "freeze");

        Assert.Equal(0, freeze.Code);
        Assert.Contains("27 memory judgments (7 queries) dropped: their memories no longer exist in the live store (merged or deleted since labelling).", freeze.Output, StringComparison.Ordinal);
        var store = new FrozenCorpusStore(Path.Combine(this.State, "eval"));
        var manifest = store.Read("v1")!;
        Assert.Equal((27, 7, 301), (manifest.DroppedMemoryJudgments, manifest.DroppedMemoryQueries, manifest.MemoryQueries));
        var frozen = new MemoryEvalWorkspace(Path.Combine(store.DirectoryOf("v1"), "memory"), this.protection.ForFrozenSource());
        frozen.VerifyRegistration();
        Assert.Empty(MemoryEvalDataset.Validate(frozen.ReadDataset()));

        async Task<(int Code, string Output)> Holdout(params string[] extra)
        {
            using var output = new StringWriter();
            var code = await MemoryEvalCli.RunAsync(
                ["holdout", "--dir", memory.Directory, .. extra], output, this.Live, _ => new Cortex.Contained.Agent.Host.Tests.Memory.Evaluation.FakeMemoryEmbedder(), CancellationToken.None, protection: this.protection);
            return (code, output.ToString());
        }

        Assert.Equal(0, (await Holdout()).Code);
        var frozenHoldout = await Holdout("--corpus", "frozen:v1");
        Assert.Equal(0, frozenHoldout.Code);
        Assert.Contains("27 memory judgments (7 queries) dropped", frozenHoldout.Output, StringComparison.Ordinal);
        var verdict = File.ReadAllText(Directory.GetFiles(frozen.RunsDirectory, "verdict.json", SearchOption.AllDirectories).Single());
        Assert.Contains("\"droppedMemoryJudgments\": 27", verdict, StringComparison.Ordinal);

        var compare = await this.RunAsync(sources, null, "compare", "--version", "v1", "--tool", "memory-eval");

        Assert.Equal(0, compare.Code);
        Assert.Contains("Like for like: 27 memory judgments (7 queries) dropped", compare.Output, StringComparison.Ordinal);
        Assert.Contains("restricted to the 281 queries labelled identically", compare.Output, StringComparison.Ordinal);
        Assert.Contains(pruned, id => EvalSplits.Assign(id) == EvalSplits.Test);
        var sameTest = dataset.Select(q => q.Id).Where(id => id[0] is 'm' or 'u' && id != "u002" && EvalSplits.Assign(id) == EvalSplits.Test).Count();
        Assert.Contains($"| hybrid-rrf60 | {sameTest} |", compare.Output, StringComparison.Ordinal);

        var package = FrozenCorpusPackage.Export(store, "v1", this.protection, Passphrase, TimeProvider.System);
        var elsewhere = new FrozenCorpusStore(Path.Combine(this.root, "elsewhere", "eval"));
        var imported = FrozenCorpusPackage.Import(elsewhere, package.Path, EvalProtection.Plaintext, Passphrase);
        Assert.Equal((27, 7), (imported.DroppedMemoryJudgments, imported.DroppedMemoryQueries));
        new MemoryEvalWorkspace(Path.Combine(elsewhere.DirectoryOf("v1"), "memory")).VerifyRegistration();
    }

    [Fact]
    public async Task Freeze_LeakFound_RefusedWithLocationsAndKindsOnly()
    {
        var sources = await FrozenCorpusBuilderTests.SeedAsync(this.State, EvalTestKeys.Ring(), this.protection, plan: "# plan\nask Krôllvik");

        var freeze = await this.RunAsync(sources, null, "freeze");

        Assert.Equal(1, freeze.Code);
        Assert.Contains("leak: history/analysis-plan.md dictionary-term ×1", freeze.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Krôllvik", freeze.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_TermAddedAfterFreeze_FoundInTheVersion()
    {
        var sources = await FrozenCorpusBuilderTests.SeedAsync(this.State, EvalTestKeys.Ring(), this.protection, extraText: "with Dorvin");
        Assert.Equal(0, (await this.RunAsync(sources, null, "freeze")).Code);
        this.protection.WriteLines(sources.LexiconPath, [.. this.protection.ReadLines(sources.LexiconPath), """{"term":"Dorvin","kind":"person"}"""]);

        var check = await this.RunAsync(sources, null, "check", "--version", "v1");

        Assert.Equal(1, check.Code);
        Assert.Contains("finding: messages.Content dictionary-term ×1", check.Output, StringComparison.Ordinal);
    }
}
