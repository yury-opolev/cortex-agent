using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// Runs the registered <see cref="IStateProjection"/>s (once per tool round; all read local SQLite),
/// isolates failing projections and enforces <see cref="StateSnapshotConfig.MaxChars"/> by dropping
/// whole sections from the highest order down.
/// </summary>
public sealed partial class StateSnapshotBuilder
{
    private readonly IReadOnlyList<IStateProjection> projections;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;
    private readonly TimeProvider time;
    private readonly ILogger<StateSnapshotBuilder> logger;

    /// <summary>Creates the builder; projections are ordered by <see cref="IStateProjection.Order"/>.</summary>
    public StateSnapshotBuilder(
        IEnumerable<IStateProjection> projections,
        IOptionsMonitor<StateSnapshotConfig> options,
        TimeProvider time,
        ILogger<StateSnapshotBuilder> logger)
    {
        ArgumentNullException.ThrowIfNull(projections);
        this.projections = [.. projections.OrderBy(p => p.Order)];
        this.options = options;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Whether the tail is rendered at all (<c>Agent:StateSnapshot:Enabled</c>).</summary>
    public bool IsEnabled => this.options.CurrentValue.Enabled;

    /// <summary>Builds the snapshot for <paramref name="context"/>. Never fails because of a projection.</summary>
    public async Task<StateSnapshot> BuildAsync(StateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var started = this.time.GetTimestamp();
        var sections = new List<StateSection>();
        var failed = 0;
        foreach (var projection in this.projections)
        {
            try
            {
                var section = await projection.RenderAsync(context, projection.BudgetChars, cancellationToken).ConfigureAwait(false);
                if (section is { Body.Length: > 0 })
                {
                    sections.Add(section);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                this.LogProjectionFailed(context.ConversationId, projection.Name, ex.GetType().Name);
            }
        }

        var maxChars = this.options.CurrentValue.MaxChars;
        var omitted = 0;
        while (sections.Count > 1 && TotalChars(sections) > maxChars)
        {
            sections.RemoveAt(sections.Count - 1);
            omitted++;
        }

        var chars = TotalChars(sections);
        var elapsedMs = (long)this.time.GetElapsedTime(started).TotalMilliseconds;
        this.LogSnapshotBuilt(context.ConversationId, sections.Count, chars, omitted, failed, elapsedMs);
        return new StateSnapshot(context.Now, sections, omitted, failed);
    }

    /// <summary>Rendered size of the sections inside the tail (<c>name:\nbody\n</c> each).</summary>
    internal static int TotalChars(IReadOnlyList<StateSection> sections) =>
        sections.Sum(s => s.Name.Length + 2 + s.Body.Length + 1);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[state] {ConversationId} snapshot built: sections={Sections} chars={Chars} omittedSections={OmittedSections} failedProjections={FailedProjections} ms={Ms}")]
    private partial void LogSnapshotBuilt(string conversationId, int sections, int chars, int omittedSections, int failedProjections, long ms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[state] {ConversationId} projection {Projection} failed: {ErrorType}")]
    private partial void LogProjectionFailed(string conversationId, string projection, string errorType);
}
