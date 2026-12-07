namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>
/// Pure rendering of the system-prompt section that follows <c>## Memory</c>. The bytes depend only on the stored index,
/// so the cached system prompt changes only when the nightly step stores a new version.
/// </summary>
public static class MemoryIndexRenderer
{
    /// <summary>Section heading (with the blank line that separates system-prompt sections).</summary>
    public const string Heading = "\n\n## What you have notes about\n";

    /// <summary>The one-line instruction under the heading.</summary>
    public const string Intro = "Topics of your long-term memory; use `memory_search` for the details.\n";

    /// <summary>The section for <paramref name="content"/>, or empty when there is nothing to show.</summary>
    public static string Render(string? content) =>
        string.IsNullOrWhiteSpace(content) ? string.Empty : Heading + Intro + content.Trim();
}
