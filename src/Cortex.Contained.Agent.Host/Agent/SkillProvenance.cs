using System.Text.Json;
using System.Text.Json.Serialization;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Whether a skill's text may enter the rich system prompt.</summary>
public enum SkillTrust
{
    /// <summary>Baseline, written in a private chat, or written elsewhere and approved by the safety check for its current text.</summary>
    Included,

    /// <summary>Written outside the private chats and rejected by the safety check (for its current text).</summary>
    Rejected,

    /// <summary>Written outside the private chats and not approved (yet): not vetted, vetting failed, or the text changed since.</summary>
    Pending,
}

/// <summary>The <c>.origin</c> sidecar of a skill folder (JSON).</summary>
/// <param name="Origin"><c>private</c> (last written in a private chat) or <c>other</c>.</param>
/// <param name="ContentSha256">SHA-256 of <c>SKILL.md</c> as it was when recorded / vetted.</param>
/// <param name="Vetting"><c>approved</c>, <c>rejected</c> or <c>pending</c> (origin <c>other</c> only).</param>
/// <param name="Rules">The rule names that failed (rejected only).</param>
/// <param name="VettedAt">When the safety check decided.</param>
public sealed record SkillOrigin(string Origin, string? ContentSha256, string? Vetting, IReadOnlyList<string>? Rules, DateTimeOffset? VettedAt);

/// <summary>
/// Where the last write of a skill came from, kept in a <c>.origin</c> sidecar in the skill's folder (the file tools refuse
/// to touch it, so it cannot be forged through them). A skill without a sidecar predates the record and is the owner's
/// baseline. The rich system prompt includes the text of a skill only when it is baseline, was written in a private chat,
/// or was written elsewhere and approved by the safety check for exactly its current text (<see cref="Assess"/>).
/// </summary>
public static class SkillProvenance
{
    /// <summary>The sidecar file name inside a skill's folder.</summary>
    public const string FileName = ".origin";

    /// <summary>Origin of a skill last written in a private chat.</summary>
    public const string PrivateOrigin = "private";

    /// <summary>Origin of a skill last written anywhere else.</summary>
    public const string OtherOrigin = "other";

    private const string Approved = "approved";
    private const string Rejected = "rejected";
    private const string Pending = "pending";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly SkillOrigin Unreadable = new(OtherOrigin, null, Pending, [], null);

    /// <summary>Lowercase hex SHA-256 of <paramref name="content"/>.</summary>
    public static string Sha256(string content) => EventHashing.Sha256Hex(content);

    /// <summary>The record, or null when there is none (baseline); an unreadable record counts as <c>other</c>, pending.</summary>
    public static SkillOrigin? Read(string skillDirectory)
    {
        var path = Path.Combine(skillDirectory, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SkillOrigin>(File.ReadAllText(path), Json) ?? Unreadable;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return Unreadable;
        }
    }

    /// <summary>Records that the skill's latest write came from a private chat.</summary>
    public static void WritePrivate(string skillDirectory, string? contentSha256) =>
        Write(skillDirectory, new SkillOrigin(PrivateOrigin, contentSha256, null, null, null));

    /// <summary>Records a write from outside the private chats with the safety check's outcome (null = not vetted yet).</summary>
    public static void WriteOther(string skillDirectory, string? contentSha256, SkillVettingResult? vetting, DateTimeOffset now)
    {
        var decided = vetting is { Status: not SkillVettingStatus.Pending };
        var status = vetting?.Status switch
        {
            SkillVettingStatus.Approved => Approved,
            SkillVettingStatus.Rejected => Rejected,
            _ => Pending,
        };
        Write(skillDirectory, new SkillOrigin(OtherOrigin, contentSha256, status, vetting?.Rules ?? [], decided ? now : null));
    }

    /// <summary>The trust of a skill whose <c>SKILL.md</c> currently reads <paramref name="content"/>.</summary>
    public static SkillTrust Assess(string skillDirectory, string content)
    {
        var origin = Read(skillDirectory);
        if (origin is null || string.Equals(origin.Origin, PrivateOrigin, StringComparison.Ordinal))
        {
            return SkillTrust.Included;
        }

        // A decision holds only for the text it was made on.
        if (!string.Equals(origin.ContentSha256, Sha256(content), StringComparison.Ordinal))
        {
            return SkillTrust.Pending;
        }

        return origin.Vetting switch
        {
            Approved => SkillTrust.Included,
            Rejected => SkillTrust.Rejected,
            _ => SkillTrust.Pending,
        };
    }

    /// <summary>
    /// Runs the safety check on <paramref name="content"/> and records the outcome (a failed or missing vetter records
    /// <c>pending</c>); returns the resulting trust. Cancellation propagates.
    /// </summary>
    public static async Task<SkillTrust> VetAndRecordAsync(string skillDirectory, string content, ISkillVetter? vetter, TimeProvider time, CancellationToken cancellationToken)
    {
        var result = new SkillVettingResult(SkillVettingStatus.Pending, []);
        if (vetter is not null)
        {
            try
            {
                result = await vetter.VetAsync(Path.GetFileName(skillDirectory), content, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Stays pending: the next refresh tries again.
            }
        }

        WriteOther(skillDirectory, Sha256(content), result, time.GetUtcNow());
        return result.Status switch
        {
            SkillVettingStatus.Approved => SkillTrust.Included,
            SkillVettingStatus.Rejected => SkillTrust.Rejected,
            _ => SkillTrust.Pending,
        };
    }

    private static void Write(string skillDirectory, SkillOrigin origin) =>
        File.WriteAllText(Path.Combine(skillDirectory, FileName), JsonSerializer.Serialize(origin, Json));
}
