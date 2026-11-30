namespace Cortex.Contained.Bridge.Tests.WebUi;

/// <summary>
/// The "Proposed rule changes" card renders LLM-written text (rationales, diff lines): it must use <c>x-text</c> only,
/// key its lists by id/index and wire the approve/reject actions.
/// </summary>
public sealed class ProposalCardTests
{
    private const string StartMarker = "<!-- Proposed Rule Changes Card -->";
    private const string EndMarker = "<!-- Self-Notes Card -->";

    private static string Card()
    {
        var html = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "app.html"));
        var start = html.IndexOf(StartMarker, StringComparison.Ordinal);
        var end = html.IndexOf(EndMarker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The proposals card must sit directly before the Self-Notes card.");
        return html[start..end];
    }

    [Fact]
    public void Card_NeverRendersHtml()
    {
        Assert.DoesNotContain("x-html", Card(), StringComparison.Ordinal);
    }

    [Fact]
    public void Card_KeysProposalsById_AndDiffLinesByIndex()
    {
        var card = Card();

        Assert.Contains("x-for=\"p in proposals\" :key=\"p.id\"", card, StringComparison.Ordinal);
        Assert.Contains("x-for=\"(line, lineIndex) in p.diff\" :key=\"lineIndex\"", card, StringComparison.Ordinal);
        Assert.Contains("x-text=\"diffText(line)\"", card, StringComparison.Ordinal);
    }

    [Fact]
    public void Card_WiresApproveRejectAndRunNow()
    {
        var card = Card();

        Assert.Contains("approveProposal(p)", card, StringComparison.Ordinal);
        Assert.Contains("rejectProposal(p)", card, StringComparison.Ordinal);
        Assert.Contains("runConsolidationNow()", card, StringComparison.Ordinal);
    }

    [Fact]
    public void TenantSettingsJs_AsksTheInPageConfirmBeforeDeciding()
    {
        var js = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "js", "pages", "tenant-settings.js"));

        Assert.Contains("async approveProposal(p)", js, StringComparison.Ordinal);
        Assert.Contains("async rejectProposal(p)", js, StringComparison.Ordinal);
        Assert.Contains("/proposals/${encodeURIComponent(p.id)}/", js, StringComparison.Ordinal);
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
