namespace Cortex.Contained.Bridge.Tests.WebUi;

/// <summary>
/// "What Emma knows about" shows the model-written topic map as text only: one x-text block (no x-for, no x-html), an
/// empty state, the build line, and no actions (read-only). Native dialogs and value-only x-for keys are covered for the
/// whole UI by <see cref="NativeDialogTests"/> and <see cref="XForKeyTests"/>.
/// </summary>
public sealed class MemoryIndexCardTests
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
    public void IndexCard_RendersTextOnly_WithAnEmptyStateAndNoActions()
    {
        var card = Between(Html(), "<!-- Memory Index Card -->", "<!-- end Memory Index Card -->");

        Assert.Contains("What Emma knows about", card, StringComparison.Ordinal);
        Assert.Contains("x-text=\"memoryIndex ? memoryIndex.content : ''\"", card, StringComparison.Ordinal);
        Assert.Contains("x-text=\"memoryIndexBuiltText()\"", card, StringComparison.Ordinal);
        Assert.Contains("Not built yet — the nightly job builds it.", card, StringComparison.Ordinal);
        Assert.Contains("Nothing is shown while there are no memories.", card, StringComparison.Ordinal);
        Assert.DoesNotContain("x-html", card, StringComparison.Ordinal);
        Assert.DoesNotContain("x-for", card, StringComparison.Ordinal);
        Assert.DoesNotContain("@click", card, StringComparison.Ordinal);
    }

    [Fact]
    public void IndexCard_SitsOnTheRecallPage()
    {
        var recall = Between(Html(), "x-data=\"tenantRecallPage()\"", "<!-- end Memory Index Card -->");

        Assert.Contains("<!-- Memory Index Card -->", recall, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_LoadsTheIndexOnInit()
    {
        var recall = Js("tenant-recall.js");

        Assert.Contains("async loadMemoryIndex()", recall, StringComparison.Ordinal);
        Assert.Contains("/memories/index", recall, StringComparison.Ordinal);
        Assert.Contains("this.loadMemoryIndex()]", recall, StringComparison.Ordinal);
        Assert.Contains("memoryIndexBuiltText()", recall, StringComparison.Ordinal);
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
