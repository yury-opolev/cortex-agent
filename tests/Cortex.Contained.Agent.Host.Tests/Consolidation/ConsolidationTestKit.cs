using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

/// <summary>Owner zone and wall-clock helpers (30 November 2026 is a Monday; Paris is UTC+01:00 in winter).</summary>
internal static class ConsolidationTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    /// <summary>Paris wall time in November/December 2026 (UTC+01:00).</summary>
    public static DateTimeOffset Local(int day, int hour, int minute = 0, int month = 11) => new(2026, month, day, hour, minute, 0, TimeSpan.FromHours(1));

    /// <summary>An owner clock in Paris over <paramref name="time"/>.</summary>
    public static OwnerClock Clock(TimeProvider time) => new(time, Paris, stampEnabled: false);

    /// <summary>A fake clock at Paris wall time.</summary>
    public static FakeTimeProvider Time(int day, int hour, int minute = 0) => new(Local(day, hour, minute));
}

/// <summary>A real <see cref="MessageStore"/> in a temp directory (unencrypted).</summary>
internal sealed class TempMessageStore : IAsyncDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"consolidation-{Guid.NewGuid():N}");

    public TempMessageStore() =>
        this.Store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);

    public MessageStore Store { get; }

    public async ValueTask DisposeAsync()
    {
        await this.Store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}

/// <summary>A scripted busy signal; <see cref="Interrupt"/> simulates an arriving message.</summary>
internal sealed class FakeActivity : IAgentActivity, IDisposable
{
    private CancellationTokenSource interrupt = new();

    /// <summary>Returned when <see cref="Script"/> is empty.</summary>
    public BusyReason Reason { get; set; }

    /// <summary>Reasons returned first, in order.</summary>
    public Queue<BusyReason> Script { get; } = new();

    public int Checks { get; private set; }

    public CancellationToken InterruptToken => this.interrupt.Token;

    public ValueTask<BusyReason> CheckAsync(CancellationToken cancellationToken)
    {
        this.Checks++;
        return ValueTask.FromResult(this.Script.Count > 0 ? this.Script.Dequeue() : this.Reason);
    }

    public void Interrupt()
    {
        var previous = this.interrupt;
        this.interrupt = new CancellationTokenSource();
        previous.Cancel();
    }

    public void Dispose() => this.interrupt.Dispose();
}

/// <summary>A step whose results come from <c>script(context, callNumber)</c> (call numbers start at 1).</summary>
internal sealed class ScriptedStep : IConsolidationStep
{
    public static readonly IReadOnlyDictionary<string, int> NoCounts = new Dictionary<string, int>();

    private readonly Func<StepContext, int, StepResult> script;

    public ScriptedStep(string name, Func<StepContext, int, StepResult>? script = null)
    {
        this.Name = name;
        this.script = script ?? ((_, _) => StepResult.Done(NoCounts));
    }

    public string Name { get; }

    public List<StepContext> Calls { get; } = [];

    public Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        this.Calls.Add(context);
        return Task.FromResult(this.script(context, this.Calls.Count));
    }
}

/// <summary>Moves a <see cref="FakeTimeProvider"/> forward one minute at a time until a task completes.</summary>
internal static class ClockDriver
{
    public static async Task<T> RunAsync<T>(FakeTimeProvider time, Task<T> task)
    {
        for (var minute = 0; minute < 24 * 60 && !task.IsCompleted; minute++)
        {
            await Task.Delay(1);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        return await task;
    }
}

/// <summary>A scripted <see cref="ILlmClient"/>: every request is recorded; unscripted calls fail.</summary>
internal sealed class ScriptedLlm : ILlmClient
{
    private readonly Lock sync = new();

    public Func<LlmCompletionRequest, CancellationToken, Task<LlmCompletionResult>> Handler { get; set; } =
        (_, _) => Task.FromResult(new LlmCompletionResult { Success = false, ErrorMessage = "unscripted" });

    public List<LlmCompletionRequest> Requests { get; } = [];

    /// <summary>Answers with <paramref name="respond"/>(system, user); null = a failed call.</summary>
    public void Answer(Func<string, string, string?> respond) =>
        this.Handler = (request, _) =>
        {
            var content = respond(request.Messages[0].Content ?? string.Empty, request.Messages[^1].Content ?? string.Empty);
            return Task.FromResult(content is null
                ? new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 503" }
                : new LlmCompletionResult { Success = true, Content = content });
        };

    public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken cancellationToken)
    {
        lock (this.sync)
        {
            this.Requests.Add(request);
        }

        return this.Handler(request, cancellationToken);
    }

    public async IAsyncEnumerable<LlmStreamChunk> StreamCompleteAsync(LlmCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }
}

/// <summary>Self-notes and skills in memory; writes only to existing targets (like the real files).</summary>
internal sealed class InMemoryRuleTargetFiles : IRuleTargetFiles
{
    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public List<string> Writes { get; } = [];

    public string? Read(string target) => this.Files.GetValueOrDefault(target);

    public bool Write(string target, string content)
    {
        if (!this.Files.ContainsKey(target))
        {
            return false;
        }

        this.Files[target] = content;
        this.Writes.Add(target);
        return true;
    }

    public IReadOnlyList<string> ListSkills() =>
        [.. this.Files.Keys.Where(k => k.StartsWith(RuleTargets.SkillPrefix, StringComparison.Ordinal)).Select(k => k[RuleTargets.SkillPrefix.Length..])];
}

