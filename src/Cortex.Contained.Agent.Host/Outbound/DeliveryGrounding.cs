using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Decides whether an outbound send is labelled and against which scope (spec §2.2), then runs the checker on the text
/// that is stored (<see cref="OutboundRequest.PersistText"/> or <see cref="OutboundRequest.Text"/>). Runs at enqueue
/// time, inside the sending run; never throws and never blocks a send.
/// </summary>
public sealed partial class DeliveryGrounding
{
    private readonly IGroundingChecker checker;
    private readonly Func<GroundingOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<DeliveryGrounding> logger;
    private readonly GroundingMetrics? metrics;

    /// <summary>Creates the service.</summary>
    public DeliveryGrounding(IGroundingChecker checker, Func<GroundingOptions> options, TimeProvider time, ILogger<DeliveryGrounding> logger, GroundingMetrics? metrics = null)
    {
        this.checker = checker;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>
    /// The labels of <paramref name="request"/>: its precomputed <see cref="OutboundRequest.Grounding"/> (digests), a
    /// fresh check for an eligible kind inside a run, or null.
    /// </summary>
    public GroundingResult? Compute(OutboundRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Grounding is not null)
        {
            return request.Grounding;
        }

        var opts = this.options();
        var now = this.time.GetUtcNow();
        var text = request.PersistText ?? request.Text;
        if (!opts.Enabled || request.Hints.IsThinking || string.IsNullOrWhiteSpace(text)
            || ScopeFor(request.Kind, RunScope.Current, opts, now) is not { } scope)
        {
            return null;
        }

        try
        {
            this.metrics?.Checked(request.Kind.Via(), request.Kind.ToWire());
            return this.checker.Check(text, scope, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.metrics?.ExtractFailure("check");
            this.LogCheckFailed(request.Kind, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The scope of a <paramref name="kind"/> send from <paramref name="run"/>, or null when it is not labelled.</summary>
    internal static GroundingScope? ScopeFor(OutboundKind kind, RunProvenance? run, GroundingOptions options, DateTimeOffset now)
    {
        if (run is null)
        {
            return null;
        }

        return kind switch
        {
            OutboundKind.Proactive or OutboundKind.Greeting when options.Proactive => new GroundingScope([run.RunId]),
            OutboundKind.Followup when options.Proactive => new GroundingScope([run.RunId]) { SubagentTaskId = run.SourceSubagentId },
            OutboundKind.Reply when options.Replies => new GroundingScope([run.RunId])
            {
                ChannelId = run.ChannelId,
                ChannelSince = now - TimeSpan.FromMinutes(options.ReplyLookbackMinutes),
            },
            _ => null,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Grounding check of a {Kind} send failed ({ErrorType}); sent without labels")]
    private partial void LogCheckFailed(OutboundKind kind, string errorType);
}
