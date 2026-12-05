namespace Cortex.Contained.Bridge.Tests.WebUi;

/// <summary>
/// The "Replay evaluation" card renders decrypted pairs and LLM-written judge reasons: <c>x-text</c> only, lists keyed by
/// id or position, pairs fetched with the grading grant and <c>no-store</c>, polling stopped when the page is left, and
/// the report's limitations, later-touched memories and the judge's evidence rule visible next to the results.
/// </summary>
public sealed class ReplayEvalCardTests
{
    private const string StartMarker = "<!-- ═══ Replay evaluation (ambient mode) ═══ -->";
    private const string EndMarker = "<!-- ═══ Delete history ═══ -->";

    private static string AppHtml() => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "app.html"));

    private static string Script() => File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "js", "components", "replay-eval.js"));

    private static string Card()
    {
        var html = AppHtml();
        var start = html.IndexOf(StartMarker, StringComparison.Ordinal);
        var end = html.IndexOf(EndMarker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The replay evaluation card must sit directly before the Delete history card.");
        return html[start..end];
    }

    [Fact]
    public void Card_NeverRendersHtml()
    {
        Assert.DoesNotContain("x-html", Card(), StringComparison.Ordinal);
    }

    [Fact]
    public void Card_KeysListsByIdOrPosition()
    {
        var card = Card();

        Assert.Contains("x-for=\"q in queries\" :key=\"q.uid\"", card, StringComparison.Ordinal);
        Assert.Contains("x-for=\"s in run.candidates\" :key=\"s.id\"", card, StringComparison.Ordinal);
        Assert.Contains("x-for=\"c in report.comparisons\" :key=\"c.id\"", card, StringComparison.Ordinal);
        Assert.Contains("x-for=\"(item, itemIndex) in report.limitations\" :key=\"itemIndex\"", card, StringComparison.Ordinal);
    }

    [Fact]
    public void Card_ShowsTheLimitationsTheLaterTouchedMemoriesAndTheEvidenceRule()
    {
        var card = Card();

        Assert.Contains("report.limitations", card, StringComparison.Ordinal);
        Assert.Contains("report.knowledgeLaterTouched", card, StringComparison.Ordinal);
        Assert.Contains("A claim it cannot verify from that evidence is neutral", card, StringComparison.Ordinal);
        Assert.Contains("blockConfusion", card, StringComparison.Ordinal);
        Assert.Contains("overuse", card, StringComparison.Ordinal);
    }

    [Fact]
    public void Script_FetchesPairsWithTheGrantAndNoStore_StopsPollingOnLeave_AndStoresNothing()
    {
        var js = Script();

        Assert.Contains("\"X-Grading-Grant\": this.calib.grant", js, StringComparison.Ordinal);
        Assert.Contains("cache: \"no-store\"", js, StringComparison.Ordinal);
        Assert.Contains("destroy() {", js, StringComparison.Ordinal);
        Assert.Contains("clearInterval(this.timer)", js, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage", js, StringComparison.Ordinal);
        Assert.DoesNotContain("sessionStorage", js, StringComparison.Ordinal);
        Assert.DoesNotContain("console.", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Card_SimulationsAreIllustrations_OpenedWithTheGrant()
    {
        var card = Card();

        Assert.Contains("illustrations, not evidence", card, StringComparison.Ordinal);
        Assert.Contains("x-for=\"s in (report.simulations || [])\" :key=\"s.sessionId + '|' + s.configurationId\"", card, StringComparison.Ordinal);
        Assert.Contains("openSimulation(s)", card, StringComparison.Ordinal);
        Assert.Contains("this.grantCall(\"simulations/open\"", Script(), StringComparison.Ordinal);
    }

    [Fact]
    public void AppHtml_LoadsTheScriptAfterTheEvaluationRun()
    {
        var html = AppHtml();
        var evalRun = html.IndexOf("<script src=\"/js/components/eval-run.js\"></script>", StringComparison.Ordinal);
        var replay = html.IndexOf("<script src=\"/js/components/replay-eval.js\"></script>", StringComparison.Ordinal);

        Assert.True(evalRun >= 0 && replay > evalRun, "replay-eval.js must be loaded after eval-run.js.");
        Assert.Contains("x-data=\"replayEvalPanel()\"", html, StringComparison.Ordinal);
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
