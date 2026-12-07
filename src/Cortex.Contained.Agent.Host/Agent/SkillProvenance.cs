namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Where the last write of a skill came from: a <c>.origin</c> sidecar in the skill's folder holds <c>private</c> (written
/// from a private chat) or <c>other</c> (anything else). A skill without a sidecar predates the record and is the owner's
/// baseline. The rich system prompt includes the full text of trusted skills only (private or baseline).
/// </summary>
public static class SkillProvenance
{
    /// <summary>The sidecar file name inside a skill's folder.</summary>
    public const string FileName = ".origin";

    private const string PrivateOrigin = "private";
    private const string OtherOrigin = "other";

    /// <summary>Records that the skill folder's latest write came from a private chat or not.</summary>
    public static void Record(string skillDirectory, bool privateOrigin) =>
        File.WriteAllText(Path.Combine(skillDirectory, FileName), privateOrigin ? PrivateOrigin : OtherOrigin);

    /// <summary>True when there is no record (baseline) or the record says private; anything else, or an unreadable record, is not trusted.</summary>
    public static bool IsTrusted(string skillDirectory)
    {
        var path = Path.Combine(skillDirectory, FileName);
        try
        {
            return !File.Exists(path) || string.Equals(File.ReadAllText(path).Trim(), PrivateOrigin, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
