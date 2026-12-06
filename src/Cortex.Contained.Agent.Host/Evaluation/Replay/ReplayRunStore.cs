using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Sub-directories of the replay store (one sealed JSON file per record).</summary>
public static class ReplayKinds
{
    public const string Sessions = "sessions";
    public const string Points = "points";
    public const string Digests = "digests";
    public const string WorkingMemory = "working-memory";
    public const string Generations = "generations";
    public const string Hygiene = "hygiene";
    public const string Judgements = "judgements";
    public const string Calibration = "calibration";
    public const string Report = "report";
    public const string Simulations = "simulations";

    /// <summary>Everything a new run replaces (the candidate list stays).</summary>
    public static readonly IReadOnlyList<string> RunScoped = [Points, Digests, WorkingMemory, Generations, Hygiene, Judgements, Calibration, Report, Simulations];
}

/// <summary>Record keys shared by the runner, the report and the API.</summary>
public static class ReplayKeys
{
    /// <summary>Conversation id of every replay LLM call (cost tracking / rate limiting in the client).</summary>
    public const string ConversationId = "eval-replay";

    public static string Generation(string pointId, string configurationId) => pointId + "|" + configurationId;

    public static string Hygiene(string pointId, string configurationId) => pointId + "|" + configurationId;

    public static string Verdict(string comparisonId, string pointId) => comparisonId + "|" + pointId;

    public static string Simulation(string sessionId, string configurationId) => sessionId + "|" + configurationId;
}

/// <summary>String values of <see cref="ReplayRunState.Status"/>.</summary>
public static class ReplayRunStatuses
{
    public const string None = "none";
    public const string Confirmed = "confirmed";
    public const string Running = "running";
    public const string Stopped = "stopped";
    public const string Cancelled = "cancelled";
    public const string Completed = "completed";
}

/// <summary>Phases of a run.</summary>
public static class ReplayPhases
{
    public const string Generate = "generate";
    public const string Hygiene = "hygiene";
    public const string Judge = "judge";
    public const string Report = "report";
    public const string Simulate = "simulate";
}

/// <summary>The run (ids, counts and money only).</summary>
public sealed class ReplayRunState
{
    public string RunId { get; set; } = string.Empty;

    public string Status { get; set; } = ReplayRunStatuses.None;

    public string? Phase { get; set; }

    /// <summary>Why the run stopped and what to do (no text from the data).</summary>
    public string? Message { get; set; }

    public List<string> SessionIds { get; set; } = [];

    public int Points { get; set; }

    public int Generated { get; set; }

    public int HygieneChecked { get; set; }

    public int Judged { get; set; }

    public int WorkingMemoryUpdates { get; set; }

    public int DigestMerges { get; set; }

    /// <summary>The largest number, for any one session, of memories created before it but changed after its start: counted in the topic index, never shown (see <see cref="ReplayKnowledgeBuilder"/>).</summary>
    public int KnowledgeLaterTouched { get; set; }

    public double SpentUsd { get; set; }

    public double BudgetUsd { get; set; }

    public ReplayEstimate? Estimate { get; set; }

    public bool CalibrationSubmitted { get; set; }

    /// <summary>The command of the latest job (<c>run</c> or <c>simulate</c>); a simulation never makes a completed run stopped.</summary>
    public string? LastCommand { get; set; }

    /// <summary>The working-memory implementation the run was confirmed with (<see cref="ReplayWorkingMemoryImplementations"/>); null for runs confirmed before it was recorded.</summary>
    public string? WorkingMemoryImplementation { get; set; }

    /// <summary>Sessions whose private channels have no tool-result or delivery events in the event log (their working-memory input has message lines only).</summary>
    public List<string> SessionsWithoutEventLines { get; set; } = [];

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>
/// Everything a replay run keeps, under <c>&lt;EvaluationDirectory&gt;/replay</c>: one JSON file per record, written
/// atomically and sealed with the evaluation key ring on an encrypted install (<see cref="EvalProtection.WriteText"/>),
/// so text from the owner's history never lies on disk in plaintext. Resume skips records that exist.
/// </summary>
public sealed class ReplayRunStore
{
    private const string StateKey = "run";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string root;
    private readonly Func<EvalProtection> protection;

    public ReplayRunStore(string root, Func<EvalProtection> protection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(protection);
        this.root = root;
        this.protection = protection;
    }

    public string Root => this.root;

    public ReplayRunState? ReadState() => this.Read<ReplayRunState>(string.Empty, StateKey);

    public void WriteState(ReplayRunState state) => this.Write(string.Empty, StateKey, state);

    public bool Exists(string kind, string key) => File.Exists(this.PathOf(kind, key));

    public T? Read<T>(string kind, string key)
        where T : class
    {
        var path = this.PathOf(kind, key);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(this.protection().ReadText(path), Json) : null;
    }

    public void Write<T>(string kind, string key, T value)
    {
        var path = this.PathOf(kind, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        this.protection().WriteText(path, JsonSerializer.Serialize(value, Json));
    }

    public IReadOnlyList<T> ReadAll<T>(string kind)
        where T : class
    {
        var directory = Path.Combine(this.root, kind);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var current = this.protection();
        return
        [
            .. Directory.EnumerateFiles(directory, "*.json")
                .Order(StringComparer.Ordinal)
                .Select(file => JsonSerializer.Deserialize<T>(current.ReadText(file), Json)!),
        ];
    }

    public void Delete(string kind)
    {
        var directory = Path.Combine(this.root, kind);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A file name for <paramref name="key"/>: readable prefix plus a hash, so distinct keys never collide.</summary>
    public static string FileName(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var safe = new string([.. key.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '_')]);
        if (safe.Length > 80)
        {
            safe = safe[..80];
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..10];
        return safe + "-" + hash + ".json";
    }

    private string PathOf(string kind, string key) => Path.Combine(this.root, kind, FileName(key));
}
