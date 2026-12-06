namespace Cortex.Contained.Bridge.Tests.WebUi;

/// <summary>
/// "On Emma's mind" renders model-written notes: x-text only, threads keyed by id, Clear behind the in-page confirm.
/// The Experiments card wires the three switches, the tail placement and Save.
/// </summary>
public sealed class WorkingMemoryCardTests
{
    private static string Html() => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "app.html"));

    private static string Js(string name) => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "js", "pages", name));

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        var to = text.IndexOf(end, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from, $"Markers '{start}' … '{end}' not found in order.");
        return text[from..to];
    }

    [Fact]
    public void MindCard_RendersTextOnly_KeysThreadsById_AndWiresClear()
    {
        var card = Between(Html(), "<!-- Working Memory Card -->", "<!-- end Working Memory Card -->");

        Assert.DoesNotContain("x-html", card, StringComparison.Ordinal);
        Assert.Contains("On Emma's mind", card, StringComparison.Ordinal);
        Assert.Contains(":key=\"t.id\"", card, StringComparison.Ordinal);
        Assert.Contains("x-text=\"t.state\"", card, StringComparison.Ordinal);
        Assert.Contains("clearWorkingMemory()", card, StringComparison.Ordinal);
    }

    [Fact]
    public void ExperimentsCard_WiresTheSwitchesPlacementAndSave()
    {
        var card = Between(Html(), "<!-- Experiments Card -->", "<!-- Proposed Rule Changes Card -->");

        Assert.Contains("x-model=\"experiments.workingMemory\"", card, StringComparison.Ordinal);
        Assert.Contains("x-model=\"experiments.compactWindow\"", card, StringComparison.Ordinal);
        Assert.Contains("x-model=\"experiments.longCacheTtl\"", card, StringComparison.Ordinal);
        Assert.Contains("x-model=\"experiments.tailPlacement\"", card, StringComparison.Ordinal);
        Assert.Contains("saveExperiments()", card, StringComparison.Ordinal);
    }

    [Fact]
    public void Scripts_CallTheApiAndConfirmInPage()
    {
        var recall = Js("tenant-recall.js");
        var settings = Js("tenant-settings.js");

        Assert.Contains("/working-memory", recall, StringComparison.Ordinal);
        Assert.Contains("async clearWorkingMemory()", recall, StringComparison.Ordinal);
        Assert.Contains("Alpine.store(\"confirm\").ask({ title: \"Clear working memory\"", recall, StringComparison.Ordinal);
        Assert.Contains("async loadExperiments()", settings, StringComparison.Ordinal);
        Assert.Contains("/experiments", settings, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "cortex-contained.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("cortex-contained.sln not found above the test directory.");
    }
}
