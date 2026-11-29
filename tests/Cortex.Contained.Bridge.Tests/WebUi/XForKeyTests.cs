using System.Text.RegularExpressions;

namespace Cortex.Contained.Bridge.Tests.WebUi;

/// <summary>
/// Alpine renders no rows at all when two items of an <c>x-for</c> share a key, so a list must never be keyed by its
/// own values (a value can repeat: the same dictionary term under two kinds, the same warning twice). Key by an id
/// field or by the position.
/// </summary>
public sealed partial class XForKeyTests
{
    [Fact]
    public void AppHtml_XForLists_AreNotKeyedByTheirOwnValues()
    {
        var html = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Cortex.Contained.Bridge", "wwwroot", "app.html"));
        var offenders = XFor().Matches(html)
            .Where(m => !m.Groups["expr"].Value.TrimStart().StartsWith('[')
                && KeyUsesValueOnly(m.Groups["item"].Value, m.Groups["index"].Value, m.Groups["key"].Value))
            .Select(m => $"line {html[..m.Index].Count(c => c == '\n') + 1}: {m.Value}")
            .ToList();

        Assert.True(offenders.Count == 0, "Key these lists by an id or the position: " + string.Join("; ", offenders));
    }

    // The key mentions the item itself (not one of its fields) and not the position.
    private static bool KeyUsesValueOnly(string item, string index, string key) =>
        Regex.IsMatch(key, $@"(?<![\w.]){Regex.Escape(item)}(?![\w.])")
        && (index.Length == 0 || !Regex.IsMatch(key, $@"(?<![\w.]){Regex.Escape(index)}(?!\w)"));

    [GeneratedRegex("""x-for="\(?(?<item>\w+)(?:,\s*(?<index>\w+))?\)?\s+in\s+(?<expr>[^"]+)"\s+:key="(?<key>[^"]+)""")]
    private static partial Regex XFor();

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
