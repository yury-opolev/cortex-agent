using System.Text.Json;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>A decided safety verdict of one skill's text (pending is simply "no entry").</summary>
/// <param name="ContentSha256">SHA-256 of the <c>SKILL.md</c> text the verdict was made on.</param>
/// <param name="Verdict"><c>approved</c> or <c>rejected</c>.</param>
/// <param name="Rules">The rule names that failed (rejected only).</param>
/// <param name="VettedAt">When the check decided.</param>
public sealed record SkillVerdict(string ContentSha256, string Verdict, IReadOnlyList<string> Rules, DateTimeOffset VettedAt);

/// <summary>
/// The skills' safety verdicts, one per skill name: <c>{ contentSha256, verdict, rules, vettedAt }</c> in a JSON file on the
/// state volume (<c>skill-verdicts.json</c>), outside the sandbox the file tools can reach. A verdict counts only for the
/// exact text it was made on. A missing or corrupt file means every skill is vetted again; a failed save keeps the verdict
/// in memory for this run.
/// </summary>
public sealed partial class SkillVerdictStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string filePath;
    private readonly ILogger<SkillVerdictStore> logger;
    private readonly Lock syncLock = new();
    private Dictionary<string, SkillVerdict>? verdicts;

    /// <summary>Creates the store over <paramref name="filePath"/>.</summary>
    public SkillVerdictStore(string filePath, ILogger<SkillVerdictStore> logger)
    {
        this.filePath = filePath;
        this.logger = logger;
    }

    /// <summary>Lowercase hex SHA-256 of a skill's text.</summary>
    public static string Sha256(string content) => EventHashing.Sha256Hex(content);

    /// <summary>The verdict of skill <paramref name="name"/> if it was made on the text with <paramref name="contentSha256"/>, else null.</summary>
    public SkillVerdict? Get(string name, string contentSha256)
    {
        lock (this.syncLock)
        {
            return this.Load().TryGetValue(name, out var verdict) && string.Equals(verdict.ContentSha256, contentSha256, StringComparison.Ordinal) ? verdict : null;
        }
    }

    /// <summary>Records (replacing) the verdict of skill <paramref name="name"/>.</summary>
    public void Put(string name, SkillVerdict verdict)
    {
        lock (this.syncLock)
        {
            var all = this.Load();
            all[name] = verdict;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(this.filePath)!);
                var temp = this.filePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(all, Json));
                File.Move(temp, this.filePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var errorType = ex.GetType().Name;
                this.LogSaveFailed(errorType);
            }
        }
    }

    private Dictionary<string, SkillVerdict> Load()
    {
        if (this.verdicts is not null)
        {
            return this.verdicts;
        }

        try
        {
            this.verdicts = File.Exists(this.filePath)
                ? JsonSerializer.Deserialize<Dictionary<string, SkillVerdict>>(File.ReadAllText(this.filePath), Json) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            var errorType = ex.GetType().Name;
            this.LogLoadFailed(errorType);
            this.verdicts = [];
        }

        return this.verdicts;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[skill-vet] verdict file unreadable ({ErrorType}); every skill is vetted again")]
    private partial void LogLoadFailed(string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[skill-vet] verdict file not saved ({ErrorType}); kept in memory")]
    private partial void LogSaveFailed(string errorType);
}
