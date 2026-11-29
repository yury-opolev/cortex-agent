using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

/// <summary>Scripted transport: records envelopes, answers from a queue, then <see cref="Default"/>.</summary>
internal sealed class FakeOutboundTransport : IOutboundTransport
{
    private readonly Queue<TransportOutcome> scripted = new();

    public List<OutboxEnvelope> Sent { get; } = [];

    public bool IsConnected { get; set; } = true;

    public bool SupportsDeliveryReports { get; set; }

    public TransportOutcome Default { get; set; } = new(TransportResult.Sent);

    public void Enqueue(params TransportOutcome[] outcomes)
    {
        foreach (var outcome in outcomes)
        {
            this.scripted.Enqueue(outcome);
        }
    }

    public Task<TransportOutcome> SendAsync(OutboxEnvelope envelope, CancellationToken cancellationToken)
    {
        this.Sent.Add(envelope);
        return Task.FromResult(this.scripted.Count > 0 ? this.scripted.Dequeue() : this.Default);
    }
}

/// <summary>Temp-file message store + fake transport + fake clock + recorder.</summary>
internal sealed class OutboxHarness : IAsyncDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"outbox-{Guid.NewGuid():N}");

    public OutboxHarness(OutboxOptions? options = null, bool withPolicy = false, bool withGrounding = false)
    {
        this.Options = options ?? new OutboxOptions();
        this.Time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero));
        this.Store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        this.Recorder = new DeliveryRecorder(this.Store, this.Time, NullLogger<DeliveryRecorder>.Instance);
        this.Policy = withPolicy
            ? new OutboundPolicy(this.Store, new ChannelCircuitBreaker(() => this.Options.Breaker, this.Time), () => this.Options, this.Time)
            : null;
        this.GroundingCache = new EvidenceValueCache(() => this.GroundingOptions, this.Time);
        this.Grounding = withGrounding
            ? new DeliveryGrounding(
                new GroundingChecker(this.GroundingCache, () => this.GroundingOptions, TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris"), NullLogger<GroundingChecker>.Instance),
                () => this.GroundingOptions,
                this.Time,
                NullLogger<DeliveryGrounding>.Instance)
            : null;
        this.Outbox = new Outbox(this.Store, this.Store, this.Transport, () => this.Options, this.Time, NullLogger<Outbox>.Instance, this.Recorder, this.Policy, grounding: this.Grounding);
    }

    public GroundingOptions GroundingOptions { get; set; } = new();

    /// <summary>The evidence cache behind <see cref="Grounding"/> (always created; used only with grounding on).</summary>
    public EvidenceValueCache GroundingCache { get; }

    /// <summary>Grounding service wired into <see cref="Outbox"/>, or null.</summary>
    public DeliveryGrounding? Grounding { get; }

    public OutboundPolicy? Policy { get; }

    public OutboxOptions Options { get; set; }

    public FakeTimeProvider Time { get; }

    public MessageStore Store { get; }

    public FakeOutboundTransport Transport { get; } = new();

    public DeliveryRecorder Recorder { get; }

    public Outbox Outbox { get; private set; } = null!;
    public static OutboundRequest Reply(string correlationId = "c1", string text = "hello", string channel = "webchat-default") => new()
    {
        Kind = OutboundKind.Reply,
        ChannelId = channel,
        ConversationId = channel,
        IdempotencyKey = "reply:" + correlationId,
        Text = text,
        CorrelationId = correlationId,
    };

    public static OutboundRequest Proactive(string key, string text = "ping", string channel = "discord-dm", string scope = "conversation", OutboundKind kind = OutboundKind.Proactive) => new()
    {
        Kind = kind,
        ChannelId = channel,
        IdempotencyKey = key,
        Text = text,
        Category = MessageCategory.Proactive,
        DedupScope = scope,
    };

    public async Task<IReadOnlyList<string>> EventTypesAsync(string operationId) =>
        (await this.Store.ListOperationAsync(operationId, CancellationToken.None)).Select(e => e.Type).ToList();

    public async Task<MessageRecord> MessageAsync(string channelId, long rowId) =>
        (await this.Store.GetMessagesAsync(channelId, visibility: MessageVisibility.All)).Single(m => m.Id == rowId);

    public async ValueTask DisposeAsync()
    {
        await this.Store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }
}
