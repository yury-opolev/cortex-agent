using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class ExperimentSettingsStoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "experiments-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(this.dir, "experiments-settings.json");

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private ExperimentSettingsStore NewStore() => new(this.FilePath, NullLogger<ExperimentSettingsStore>.Instance);

    [Fact]
    public void Resolve_NonNullOverridesWin_NullKeepsTheConfiguredValue()
    {
        var baseline = new WorkingMemoryOptions { Enabled = false, CompactWindow = true, MaxThreads = 5 };

        var effective = ExperimentSettings.Resolve(baseline, new ExperimentOverrides { WorkingMemory = true, TailPlacement = TailPlacement.Before });

        Assert.True(effective.Enabled);
        Assert.True(effective.CompactWindow);
        Assert.False(effective.LongCacheTtl);
        Assert.Equal(TailPlacement.Before, effective.TailPlacement);
        Assert.Equal(5, effective.MaxThreads);
        Assert.False(baseline.Enabled);
    }

    [Fact]
    public void OverriddenNames_ListsOnlyTheSetSwitches()
    {
        Assert.Equal(["workingMemory", "longCacheTtl"], ExperimentSettings.OverriddenNames(new ExperimentOverrides { WorkingMemory = false, LongCacheTtl = true }));
    }

    [Fact]
    public void RichSystemPrompt_ResolvesPersistsAndIsListedAsOverridden()
    {
        Assert.True(this.NewStore().Apply(new ExperimentOverrides { RichSystemPrompt = true }, resetToDefaults: false).Applied);

        var reloaded = this.NewStore().Current;

        Assert.True(reloaded.RichSystemPrompt);
        Assert.Contains("\"richSystemPrompt\": true", File.ReadAllText(this.FilePath), StringComparison.Ordinal);
        Assert.True(ExperimentSettings.Resolve(new WorkingMemoryOptions(), reloaded).RichSystemPrompt);
        Assert.False(ExperimentSettings.Resolve(new WorkingMemoryOptions { RichSystemPrompt = true }, new ExperimentOverrides { RichSystemPrompt = false }).RichSystemPrompt);
        Assert.Equal(["richSystemPrompt"], ExperimentSettings.OverriddenNames(reloaded));
    }

    [Fact]
    public void Store_MissingFile_HasNoOverrides()
    {
        Assert.Equal(ExperimentOverrides.None, this.NewStore().Current);
    }

    [Fact]
    public void Store_Apply_PersistsAndReloads()
    {
        var result = this.NewStore().Apply(new ExperimentOverrides { WorkingMemory = true, TailPlacement = TailPlacement.Before }, resetToDefaults: false);

        Assert.True(result.Applied);
        var reloaded = this.NewStore().Current;
        Assert.True(reloaded.WorkingMemory);
        Assert.Equal(TailPlacement.Before, reloaded.TailPlacement);
        Assert.Null(reloaded.CompactWindow);
        Assert.Contains("\"tailPlacement\": \"before\"", File.ReadAllText(this.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public void Store_ApplyMerges_NullMembersKeepTheirValue()
    {
        var store = this.NewStore();
        store.Apply(new ExperimentOverrides { WorkingMemory = true }, resetToDefaults: false);

        store.Apply(new ExperimentOverrides { CompactWindow = true }, resetToDefaults: false);

        Assert.True(store.Current.WorkingMemory);
        Assert.True(store.Current.CompactWindow);
    }

    [Fact]
    public void Store_ApplyWithReset_StartsFromNoOverrides()
    {
        var store = this.NewStore();
        store.Apply(new ExperimentOverrides { WorkingMemory = true, LongCacheTtl = true }, resetToDefaults: false);

        store.Apply(new ExperimentOverrides { CompactWindow = false }, resetToDefaults: true);

        Assert.Null(store.Current.WorkingMemory);
        Assert.Null(store.Current.LongCacheTtl);
        Assert.False(store.Current.CompactWindow);
    }

    [Fact]
    public void Store_UndefinedTailPlacement_IsRejectedAndNotSaved()
    {
        var store = this.NewStore();

        var result = store.Apply(new ExperimentOverrides { TailPlacement = (TailPlacement)9 }, resetToDefaults: false);

        Assert.False(result.Applied);
        Assert.NotEmpty(result.Errors);
        Assert.False(File.Exists(this.FilePath));
    }

    [Fact]
    public void Store_CorruptFile_FallsBackToNoOverrides()
    {
        Directory.CreateDirectory(this.dir);
        File.WriteAllText(this.FilePath, "{ not json");

        Assert.Equal(ExperimentOverrides.None, this.NewStore().Current);
    }

    [Theory]
    [InlineData("7")]
    [InlineData("\"7\"")]
    [InlineData("1")]
    [InlineData("\"sideways\"")]
    [InlineData("true")]
    public void Store_InvalidTailPlacementInTheFile_IsTreatedAsUnsetAndTheOtherSwitchesSurvive(string value)
    {
        Directory.CreateDirectory(this.dir);
        File.WriteAllText(this.FilePath, "{ \"workingMemory\": true, \"longCacheTtl\": false, \"tailPlacement\": " + value + " }");
        var store = this.NewStore();

        Assert.Null(store.Current.TailPlacement);
        Assert.True(store.Current.WorkingMemory);
        Assert.False(store.Current.LongCacheTtl);
        var result = store.Apply(new ExperimentOverrides { CompactWindow = true }, resetToDefaults: false);

        Assert.True(result.Applied);
        var reloaded = this.NewStore().Current;
        Assert.True(reloaded.WorkingMemory);
        Assert.False(reloaded.LongCacheTtl);
        Assert.True(reloaded.CompactWindow);
        Assert.Null(reloaded.TailPlacement);
    }

    [Fact]
    public void Store_ValidTailPlacementNameInTheFile_IsKept()
    {
        Directory.CreateDirectory(this.dir);
        File.WriteAllText(this.FilePath, "{ \"tailPlacement\": \"before\" }");

        Assert.Equal(TailPlacement.Before, this.NewStore().Current.TailPlacement);
    }

    [Fact]
    public void Provider_ReadsTheOverridesOnEveryCall()
    {
        var overrides = ExperimentOverrides.None;
        var provider = new ExperimentSettingsProvider(() => new WorkingMemoryOptions(), () => overrides);
        Assert.False(provider.Current.Enabled);

        overrides = new ExperimentOverrides { WorkingMemory = true };

        Assert.True(provider.Current.Enabled);
    }
}
