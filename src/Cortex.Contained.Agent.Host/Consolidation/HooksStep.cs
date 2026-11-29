namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>An existing maintenance job run by the hooks step (no LLM budget; its own logic is unchanged).</summary>
public interface IConsolidationHook
{
    /// <summary>Stable counter name (snake_case).</summary>
    string Name { get; }

    /// <summary>Runs the job for <paramref name="targetDate"/> and returns its main count.</summary>
    Task<int> RunAsync(DateOnly targetDate, CancellationToken cancellationToken);
}

/// <summary>An <see cref="IConsolidationHook"/> over a delegate (adapters are built in <c>Program.cs</c>).</summary>
public sealed class DelegateConsolidationHook : IConsolidationHook
{
    private readonly Func<DateOnly, CancellationToken, Task<int>> run;

    /// <summary>Creates the hook.</summary>
    public DelegateConsolidationHook(string name, Func<DateOnly, CancellationToken, Task<int>> run)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(run);
        this.Name = name;
        this.run = run;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public Task<int> RunAsync(DateOnly targetDate, CancellationToken cancellationToken) => this.run(targetDate, cancellationToken);
}

/// <summary>(a) Runs every hook once per night; a failing hook is counted (<c>&lt;name&gt;_failed</c>) and the rest still run.</summary>
public sealed partial class HooksStep : IConsolidationStep
{
    private readonly IReadOnlyList<IConsolidationHook> hooks;
    private readonly ILogger<HooksStep> logger;

    /// <summary>Creates the step.</summary>
    public HooksStep(IEnumerable<IConsolidationHook> hooks, ILogger<HooksStep> logger)
    {
        ArgumentNullException.ThrowIfNull(hooks);
        this.hooks = [.. hooks];
        this.logger = logger;
    }

    /// <inheritdoc />
    public string Name => ConsolidationSteps.Hooks;

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var counts = new StepCounts();
        foreach (var hook in this.hooks)
        {
            var hookName = hook.Name;
            try
            {
                counts.Add(hookName, await hook.RunAsync(context.TargetDate, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var errorType = ex.GetType().Name;
                this.LogHookFailed(hookName, errorType);
                counts.Add(hookName + "_failed");
            }
        }

        return StepResult.Done(counts.Snapshot());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[consolidation] hook {Hook} failed: {ErrorType}")]
    private partial void LogHookFailed(string hook, string errorType);
}
