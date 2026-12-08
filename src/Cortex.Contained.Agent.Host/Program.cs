using System.Globalization;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Autonomy;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Llm;
using Cortex.Contained.Agent.Host.Scheduler;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Config.Yaml;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Services;
using MemoryMcp.Core.Storage;
using Microsoft.Extensions.Options;
using OllamaSharp;
using Serilog;

// The in-container evaluation CLIs never hold the storage key: on an encrypted install the commands that copy
// stores run as evaluation jobs inside the agent process instead (scripts/Invoke-CortexEval.ps1).
if (args.Length > 0 && args[0] is "history-smoke" or "history-eval" or "memory-eval"
    && await EvaluationGuard.RefuseWhenEncryptedAsync(EvaluationGuard.CliConfiguration(), args, Console.Out).ConfigureAwait(false))
{
    Environment.ExitCode = EvaluationGuard.RefusedExitCode;
    return;
}

// Local smoke-evaluation CLI (§14.2), run with `docker exec`:
// dotnet Cortex.Contained.Agent.Host.dll history-smoke <init|generate-queries|pool|register|run>
if (args.Length > 0 && string.Equals(args[0], "history-smoke", StringComparison.Ordinal))
{
    Environment.ExitCode = await Cortex.Contained.Agent.Host.History.Evaluation.Smoke.HistorySmokeCli
        .RunAsync(args[1..], Console.Out, CancellationToken.None).ConfigureAwait(false);
    return;
}

// Hybrid-search evaluation protocol CLI (increment 3, §4.2): history-eval <init|validate|guard|register|ablate|holdout|kappa>
if (args.Length > 0 && string.Equals(args[0], "history-eval", StringComparison.Ordinal))
{
    Environment.ExitCode = await Cortex.Contained.Agent.Host.History.Evaluation.HistoryEvalCli
        .RunAsync(args[1..], Console.Out, CancellationToken.None).ConfigureAwait(false);
    return;
}

// Hybrid memory-search evaluation CLI (increment 4, Gate H for memory):
// memory-eval <init|sample|validate|guard|pool|register|ablate|holdout|kappa>
if (args.Length > 0 && string.Equals(args[0], "memory-eval", StringComparison.Ordinal))
{
    Environment.ExitCode = await Cortex.Contained.Agent.Host.Memory.Evaluation.MemoryEvalCli
        .RunAsync(args[1..], Console.Out, CancellationToken.None).ConfigureAwait(false);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// --- YAML Configuration Source ---
builder.Configuration.AddYamlFile("cortex.yml", optional: true, reloadOnChange: true);

// --- Structured Logging (Serilog) ---
// Agent Host runs inside Docker — no secrets to redact, but structured output is critical for observability.
builder.Host.UseSerilog((context, loggerConfig) =>
{
    loggerConfig
        .ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Application", "Cortex.Contained.Agent.Host")
        .WriteTo.Console(
            formatProvider: CultureInfo.InvariantCulture,
            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.File(
            path: Path.Combine(
                Environment.GetEnvironmentVariable("CORTEX_DATA_PATH") ?? "/app/data",
                "logs", "agent-.log"),
            rollingInterval: Serilog.RollingInterval.Day,
            retainedFileCountLimit: 14,
            formatProvider: CultureInfo.InvariantCulture,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}");
});

// --- Configuration via Options Pattern ---
builder.Services.AddOptions<AgentConfig>()
    .Bind(builder.Configuration.GetSection("Agent"))
    .ValidateDataAnnotations()
    .ValidateOnStart();

// --- Authentication ---
var hubToken = builder.Configuration["CORTEX_HUB_TOKEN"]
    ?? builder.Configuration["HubToken"]
    ?? builder.Configuration["Agent:Security:HubToken"]
    ?? throw new InvalidOperationException("Hub token not configured. Set CORTEX_HUB_TOKEN environment variable.");

builder.Services.AddAuthentication(HubTokenDefaults.AuthenticationScheme)
    .AddScheme<HubTokenAuthOptions, HubTokenAuthHandler>(
        HubTokenDefaults.AuthenticationScheme,
        options =>
        {
            options.Token = hubToken;

            // Configurable rate limiting
            if (int.TryParse(builder.Configuration["Auth:MaxAttempts"], out var maxAttempts))
            {
                options.MaxAttempts = maxAttempts;
            }

            if (int.TryParse(builder.Configuration["Auth:LockoutSeconds"], out var lockout))
            {
                options.LockoutDuration = TimeSpan.FromSeconds(lockout);
            }
        });
builder.Services.AddAuthorization();

// --- SignalR ---
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaximumReceiveMessageSize = 50 * 1024 * 1024; // 50MB for large import payloads
    options.StreamBufferCapacity = 20;
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(60);
});

// --- Agent Services ---
var sandboxRoot = builder.Configuration["CORTEX_DATA_PATH"] ?? "/app/data";
var stateRoot = builder.Configuration["CORTEX_STATE_PATH"] ?? "/app/state";

// Initialize tool output truncation (saves oversized results to disk, cleans up stale files)
ToolOutputTruncator.Initialize(sandboxRoot);

// Register SessionConfig as a singleton resolved from AgentConfig.Sessions (backward compat)
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IOptions<AgentConfig>>().Value.Sessions);

builder.Services.AddSingleton<AgentSessionStore>();

// --- Message Store (per-tenant SQLite persistence; encrypted at rest when Storage:EncryptAtRest, D4) ---
var storageOptions = builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
// Encryption at rest is on when configured, when the owner enabled it (marker in the state volume) or when
// encrypted files already exist: a reset configuration can never make the agent write plaintext again.
var storageEncryption = StorageEncryptionContext.Resolve(
    storageOptions,
    StorageLayout.From(stateRoot, sandboxRoot, builder.Configuration.GetSection(MemoryMcpOptions.SectionName).Get<MemoryMcpOptions>() ?? new MemoryMcpOptions()));
builder.Services.AddSingleton(storageEncryption);
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Storage.StorageKeyRing
{
    ExpectedFingerprint = storageEncryption.Marker?.KeyFingerprint,
});
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Storage.MessageStore(
        Path.Combine(stateRoot, "messages.db"),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<Cortex.Contained.Agent.Host.Storage.MessageStore>(),
        storageEncryption.Enabled
            ? new MessageStoreEncryption(sp.GetRequiredService<StorageKeyRing>(), TimeSpan.FromSeconds(storageOptions.KeyWaitSeconds))
            : null));
builder.Services.AddSingleton<IStorageState>(sp => sp.GetRequiredService<MessageStore>());

// Context compiler part B: rolling conversation digests live in messages.db (docs/context-compiler.md).
builder.Services.AddSingleton<IConversationDigestStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton(sp => new DigestMigration(
    sp.GetRequiredService<IConversationDigestStore>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<DigestMigration>>()));

// --- Episodic history locator (increment 1): journal-fed FTS5 index, recall tools, erasure ---
builder.Services.Configure<HistoryOptions>(builder.Configuration.GetSection(HistoryOptions.SectionName));
// Recall settings (owner's runtime overrides from the Bridge "Recall" page): <state>/recall-settings.json,
// applied over History, Reranker and MemoryMcp:Search options via post-configure + change token.
Cortex.Contained.Agent.Host.Recall.RecallSettingsRegistration.AddRecallSettings(builder.Services, stateRoot);
builder.Services.AddSingleton<IHistorySource>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<IHistoryErasureStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.IMemoryQuarantineSource>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<HistoryAccessGate>();
builder.Services.AddSingleton<HistoryStatus>();
builder.Services.AddSingleton<HistoryToolsSwitch>();
builder.Services.AddSingleton(sp => new HistoryIndexGenerations(
    Path.Combine(stateRoot, "history"),
    storageEncryption.Enabled ? sp.GetRequiredService<StorageKeyRing>() : null,
    sp.GetRequiredService<ILogger<HistoryIndexGenerations>>()));
builder.Services.AddSingleton<IHistoryEmbedder, OllamaHistoryEmbedder>();
builder.Services.AddSingleton<HistoryProjector>();
builder.Services.AddSingleton<HistoryRecallService>();
builder.Services.AddSingleton<IErasureStep, IndexErasureStep>();
builder.Services.AddSingleton<IErasureStep, MessagesWalErasureStep>();
builder.Services.AddSingleton<IErasureStep>(new ToolOutputErasureStep(Path.Combine(sandboxRoot, "tool-output")));
builder.Services.AddSingleton<IErasureStep, SubagentErasureStep>();
builder.Services.AddSingleton<IErasureStep>(sp => new SmokeArtifactErasureStep(
    sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>(),
    sp.GetService<Cortex.Contained.Agent.Host.Evaluation.Frozen.FrozenCorpusStore>(),
    sp.GetService<TimeProvider>(),
    Cortex.Contained.Agent.Host.Evaluation.Calibration.CalibrationArchive.RootIn(storageEncryption.Layout.EvaluationDirectory),
    Cortex.Contained.Agent.Host.Memory.Evaluation.MemoryEvalWorkspace.DefaultDirectory));
builder.Services.AddSingleton<IErasureStep, VacuumErasureStep>();
builder.Services.AddSingleton<IErasureStep, Cortex.Contained.Agent.Host.Memory.DependentMemoryErasureStep>();
builder.Services.AddSingleton<IErasureStep>(sp => new Cortex.Contained.Agent.Host.Memory.MemorySourcePruneStep(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryCreationTimes>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryQuarantineSource>(),
    sp.GetRequiredService<IMemoryService>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Memory.MemorySourcePruneStep>>()));
builder.Services.AddSingleton(sp =>
    new HistoryPurgeService(
        sp.GetRequiredService<IHistoryErasureStore>(),
        sp.GetRequiredService<HistoryAccessGate>(),
        sp.GetRequiredService<HistoryProjector>(),
        sp.GetServices<IErasureStep>(),
        sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<HistoryPurgeService>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(),
        richPrompt: sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>()));
builder.Services.AddSingleton<HistoryHealthReporter>();
builder.Services.AddHostedService<HistoryProjectorService>();
builder.Services.AddHostedService<HistoryMaintenanceService>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Tools.IConversationToolGate, HistoryToolsGate>();

// --- Reranker (increment 5): cortex-reranker sidecar after hybrid fusion; off until the Bridge grants it ---
builder.Services.Configure<Cortex.Contained.Agent.Host.Reranking.RerankerOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Reranking.RerankerOptions.SectionName));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Reranking.RerankerAccess>();
// Request logging off: the handler pipeline logs nothing about rerank calls (they carry history text).
builder.Services.AddHttpClient(Cortex.Contained.Agent.Host.Reranking.LlamaServerReranker.HttpClientName).RemoveAllLoggers();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Reranking.IReranker>(sp =>
    new Cortex.Contained.Agent.Host.Reranking.LlamaServerReranker(
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Reranking.RerankerOptions>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Reranking.RerankerAccess>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Reranking.RerankStage>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Reranking.IRerankStage>(
    sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Reranking.RerankStage>());

// --- Event log and provenance (increment 2): events in messages.db, tool payload policy ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.KnownSecrets>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IEventLog>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.ToolEventPayloads>();

// --- Evidence grounding (docs/superpowers/specs/2026-11-29-evidence-grounding-design.md): in-memory evidence values,
// labels computed at send time, content-free spans on delivery_attempted ---
builder.Services.Configure<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions.SectionName));
builder.Services.AddSingleton(_ => new Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(sp =>
{
    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
    return new Cortex.Contained.Agent.Host.Events.Grounding.EvidenceValueCache(
        () => groundingOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
});
builder.Services.AddSingleton(sp =>
{
    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
    return new Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(),
        () => groundingOptions.CurrentValue,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.Grounding.IGroundingChecker>(sp =>
{
    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
    return new Cortex.Contained.Agent.Host.Events.Grounding.GroundingChecker(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(),
        () => groundingOptions.CurrentValue,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.Grounding.GroundingChecker>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
});
builder.Services.AddSingleton(sp =>
{
    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IGroundingChecker>(),
        () => groundingOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.SubagentEvidenceIndex>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IToolEventRecorder>(sp => new Cortex.Contained.Agent.Host.Events.ToolEventRecorder(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ToolEventPayloads>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.ToolEventRecorder>>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.SubagentEvidenceIndex>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>();
builder.Services.Configure<Cortex.Contained.Agent.Host.Agent.ReplyRuleOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Agent.ReplyRuleOptions.SectionName));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundMetrics>()));

// --- Outbound gateway (docs/superpowers/specs/2026-11-29-outbox-reply-rule-design.md) ---
builder.Services.Configure<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Outbound.OutboxOptions.SectionName));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutboundTransport>(sp =>
{
    var accessor = sp.GetRequiredService<BridgeClientAccessor>();
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.BridgeOutboundTransport(
        () => accessor.Client, () => accessor.SupportsDeliveryReports, () => outboxOptions.CurrentValue, sp.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.ChannelCircuitBreaker(() => outboxOptions.CurrentValue.Breaker, sp.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.OutboundPolicy(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.ChannelCircuitBreaker>(),
        () => outboxOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.OutboundMetrics(sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.ChannelCircuitBreaker>()));
builder.Services.AddSingleton(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.Outbox(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<MessageStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboundTransport>(),
        () => outboxOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Outbox>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundPolicy>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundMetrics>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding>());
});
// --- Proactivity governance (docs/superpowers/specs/2026-11-29-proactivity-governance-design.md): quiet hours,
// budgets, urgency and digests in front of the outbox. Producers get the governed IOutbox; the digest release and the
// Bridge reports use Outbox directly.
builder.Services.Configure<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions.SectionName));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton(_ => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics());
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyRefResolver(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>()));
builder.Services.AddSingleton(sp =>
{
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
        () => notifySettings.Current,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone);
});
builder.Services.AddSingleton(sp =>
{
    var notifyOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions>>();
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyControlService(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore>(),
        () => notifyOptions.CurrentValue,
        () => notifySettings.Current,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().ZoneLabel);
});
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore(
    Path.Combine(stateRoot, "notify-settings.json"),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore>>()));
builder.Services.AddSingleton(sp =>
{
    var notifyOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider(
        () => notifyOptions.CurrentValue,
        overrides: () => sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore>().Current,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>>());
});
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutbox>(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    var scheduler = sp.GetRequiredService<SchedulerService>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.GovernedOutbox(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        () => notifySettings.Current,
        () => outboxOptions.CurrentValue.Enabled,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        taskId => scheduler.GetTask(taskId)?.Urgent == true,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.GovernedOutbox>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding>());
});
builder.Services.AddSingleton(sp =>
{
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();

    // A digest that fails after its items settled puts them back in the queue.
    sp.GetRequiredService<MessageStore>().OutboxObserver = new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyDigestRequeuer(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyDigestRequeuer>>());
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>(),
        () => notifySettings.Current,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
        // Where a queued item came from decides how its digest is read by working memory (the guild boundary).
        isPrivateOrigin: origin => sp.GetRequiredService<Func<WorkingMemoryOptions>>()().IsPrivateChannel(origin));
});
builder.Services.AddHostedService(sp =>
{
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaseService(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser>(),
        () => notifySettings.Current,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaseService>>(),
        sp.GetRequiredService<IStorageState>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IDeliveryReportSink>(sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>());
builder.Services.AddHostedService(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.OutboxSweeper(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>(),
        () => outboxOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.OutboxSweeper>>(),
        sp.GetRequiredService<IStorageState>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.DeliveryReportBuilder>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.EventRecallService>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IEventBackfillStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.EventBackfillService>();

// --- Operational metrics (thread-safe singleton; surfaced via health/ping) ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.AgentMetrics>();

builder.Services.AddSingleton(sp =>
{
    var agentConfig = sp.GetRequiredService<IOptions<AgentConfig>>().Value;
    return new DirectLlmClient(
        sp.GetRequiredService<IHttpClientFactory>(),
        sp.GetRequiredService<ILogger<DirectLlmClient>>(),
        Cortex.Contained.Agent.Host.Llm.Providers.LlmStreamTimeouts.FromSeconds(
            agentConfig.LlmFirstTokenTimeoutSeconds,
            agentConfig.LlmStreamIdleTimeoutSeconds,
            agentConfig.LlmStreamMaxDurationSeconds),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.AgentMetrics>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.KnownSecrets>());
});
builder.Services.AddSingleton<ILlmClient>(sp => sp.GetRequiredService<DirectLlmClient>());

// HttpClient for direct LLM provider calls.
// Note: .NET's built-in HTTP logging redacts query strings (shows ?*).
// Our LogLlmRequest logs the full URL including query params.
builder.Services.AddHttpClient("llm-direct");

// HttpClient for downloading media attachments (Discord image URLs, etc.)
builder.Services.AddHttpClient("media-download");

// HttpClient for the embedding-endpoint "Test connection" probe. Short timeout so
// the UI fails fast rather than hanging when an endpoint is unreachable.
builder.Services.AddHttpClient("embedding-probe", c =>
{
    c.Timeout = TimeSpan.FromSeconds(10);
});

// --- Message Queue ---
builder.Services.AddSingleton(sp =>
    new AgentMessageChannel(sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.AgentMetrics>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.SubagentMessageRouter>();

// --- Memory Services (MemoryMcp.Core) ---
builder.Services.AddMemoryMcpCore(builder.Configuration);

// A deleted memory or a title edit — owner, agent tools, consolidation, compaction — prunes the memory index, which keeps
// topic keywords of the memories it was built from. Decorates the registered IMemoryService so all callers are covered; the
// pruner is resolved lazily because it reads titles through the memory management service, which sits on this service.
{
    var memoryServiceDescriptor = builder.Services.Single(d => d.ServiceType == typeof(IMemoryService));
    builder.Services.Remove(memoryServiceDescriptor);
    builder.Services.AddSingleton<IMemoryService>(sp => new Cortex.Contained.Agent.Host.MemoryIndex.IndexMaintainingMemoryService(
        (IMemoryService)ActivatorUtilities.CreateInstance(sp, memoryServiceDescriptor.ImplementationType!),
        () => sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexPruner>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.MemoryIndex.IndexMaintainingMemoryService>>(),
        richPrompt: sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>()));
}

// --- Encryption at rest of the memory store (memory.db + *.memory.data) under the tenant key (D4) ---
if (storageEncryption.Enabled)
{
    builder.Services.AddSingleton(sp => new EncryptedMemoryStore(
        sp.GetRequiredService<IOptions<MemoryMcpOptions>>(),
        sp.GetRequiredService<StorageKeyRing>(),
        TimeSpan.FromSeconds(storageOptions.KeyWaitSeconds),
        sp.GetRequiredService<ILoggerFactory>()));
    builder.Services.AddSingleton<IMemoryStore>(sp => sp.GetRequiredService<EncryptedMemoryStore>());
    builder.Services.AddSingleton<IMemoryAtRest>(sp => sp.GetRequiredService<EncryptedMemoryStore>());
    builder.Services.AddHostedService<EncryptedStorageOpener>();
}
else
{
    builder.Services.AddSingleton<IMemoryAtRest, PlaintextMemoryAtRest>();
}

// --- Owner switch and status of encryption at rest (Bridge Storage page, /health) ---
builder.Services.AddSingleton(new StorageInventory(storageEncryption.Layout));
builder.Services.AddSingleton<IDiskSpace, DriveDiskSpace>();
builder.Services.AddSingleton(sp => new StorageEncryptionService(
    storageEncryption,
    sp.GetRequiredService<StorageKeyRing>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<StorageInventory>(),
    sp.GetRequiredService<IDiskSpace>(),
    sp.GetRequiredService<IHostApplicationLifetime>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<StorageEncryptionService>>(),
    storageEncryption.Enabled ? sp.GetRequiredService<EncryptedMemoryStore>() : null,
    // Inside the container Docker restarts the agent (restart: unless-stopped) after it stops itself.
    selfRestart: string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)));

// --- Evaluation jobs (history-eval, memory-eval) inside the agent process, where the storage key lives ---
Cortex.Contained.Agent.Host.Evaluation.EvaluationRegistration.AddEvaluation(builder.Services, storageEncryption, builder.Configuration);

// --- Memory Settings Store (runtime-mutable overrides for memory options) ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>();
builder.Services.AddSingleton<IPostConfigureOptions<MemoryMcpOptions>,
    Cortex.Contained.Agent.Host.Memory.MemoryMcpPostConfigure>();
builder.Services.AddSingleton<IPostConfigureOptions<Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions>,
    Cortex.Contained.Agent.Host.Memory.MemoryCompactionPostConfigure>();
builder.Services.AddSingleton<IOptionsChangeTokenSource<MemoryMcpOptions>,
    Cortex.Contained.Agent.Host.Memory.MemorySettingsChangeTokenSource<MemoryMcpOptions>>();
builder.Services.AddSingleton<IOptionsChangeTokenSource<Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions>,
    Cortex.Contained.Agent.Host.Memory.MemorySettingsChangeTokenSource<Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions>>();

// Skills: specialized workflows stored under data/skills/{name}/SKILL.md
var skillRegistry = new Cortex.Contained.Agent.Host.Agent.SkillRegistry(Path.Combine(sandboxRoot, "skills"));
builder.Services.AddSingleton(skillRegistry);

// --- Agent Tools ---
builder.Services.AddSingleton<IAgentTool>(new FileReadTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new FileWriteTool(sandboxRoot, skillRegistry));
builder.Services.AddSingleton<IAgentTool>(new FileEditTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new FileListTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new FileDeleteTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new FileFindTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new RunCommandTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new GrepTool(sandboxRoot));
builder.Services.AddSingleton<IAgentTool>(new DateTimeTool());
builder.Services.AddSingleton<IAgentTool>(sp =>
    new HistoryListChannelsTool(sp.GetRequiredService<MessageStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new HistoryReadTool(
        sp.GetRequiredService<MessageStore>(),
        sp.GetRequiredService<HistoryRecallService>(),
        sp.GetRequiredService<HistoryToolsSwitch>(),
        sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>(),
        gate: sp.GetRequiredService<HistoryAccessGate>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new HistorySearchTool(
        sp.GetRequiredService<HistoryRecallService>(),
        sp.GetRequiredService<HistoryToolsSwitch>(),
        sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new EventGetTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.EventRecallService>(),
        sp.GetRequiredService<HistoryToolsSwitch>(),
        sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>()));
// ContextBootstrapTool removed — replaced by self-notes (self_notes_read/write)

// Self-notes: agent-managed operational knowledge (injected into system prompt)
var selfNotesStore = new Cortex.Contained.Agent.Host.Agent.SelfNotesStore(Path.Combine(stateRoot, "self-notes.md"));
builder.Services.AddSingleton(selfNotesStore);

// System prompt: user-editable templates + authorable segments (injected into system prompt)
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Agent.SystemPromptStore(
        Path.Combine(sandboxRoot, "system-prompt.json"),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Agent.SystemPromptStore>>()));

// --- External Agent (Claude Code) Relay ---
builder.Services.AddOptions<Cortex.Contained.Agent.Host.Coding.CodingAgentOptions>()
    .Bind(builder.Configuration.GetSection("Coding"));
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore(stateRoot));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Coding.CodingAgentEventBus>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(sp =>
    new Cortex.Contained.Agent.Host.Coding.SignalRCodingAgent(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Hubs.BridgeClientAccessor>(),
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Cortex.Contained.Agent.Host.Coding.CodingAgentOptions>>().Value));
builder.Services.AddSingleton(TimeProvider.System);

// The owner's wall clock (History:TimeZone, else the machine's local zone): feeds the
// current-time stamp on the final message of every turn and subagent run.
builder.Services.AddSingleton(sp =>
    Cortex.Contained.Agent.Host.Agent.OwnerClock.FromHistoryOptions(
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>().CurrentValue,
        sp.GetRequiredService<IOptions<AgentConfig>>().Value.CurrentTimeStamp.Enabled));
builder.Services.AddHostedService<Cortex.Contained.Agent.Host.Coding.CodingAgentInjectionService>();
builder.Services.AddHostedService<Cortex.Contained.Agent.Host.Coding.CodingAgentExpirySweeper>();

// External agent tools
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionStartTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionSendTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionStatusTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionHistoryTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionListTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionResumeTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionEndTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionInterruptTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionRespondTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingSessionSetGoalTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.Coding.CodingFoldersListTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>()));

builder.Services.AddSingleton<IAgentTool>(new SelfNotesReadTool(selfNotesStore));
builder.Services.AddSingleton<IAgentTool>(new SelfNotesWriteTool(selfNotesStore));
builder.Services.AddSingleton<IAgentTool>(sp => new Cortex.Contained.Agent.Host.Tools.BuiltIn.NotifyMuteTool(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyRefResolver>(),
    taskId => sp.GetRequiredService<SchedulerService>().GetTask(taskId)?.Description,
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone));
builder.Services.AddSingleton<IAgentTool>(sp => new Cortex.Contained.Agent.Host.Tools.BuiltIn.NotifyUnmuteTool(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>()));
builder.Services.AddSingleton<IAgentTool>(sp => new Cortex.Contained.Agent.Host.Tools.BuiltIn.NotifyMutesListTool(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone));

// --- Voice speaker identification (Agent.Host side) ---
// The voiceprint SQLite store always exists (so the hub can answer GET
// queries cheaply even when speaker-ID is disabled). The embedder,
// orchestrator, and enrollment tools are only registered when a real ONNX
// model is available — Agent.Host must use the SAME model as the Bridge so
// the voiceprints it stores during enrollment will match what the Bridge's
// verifier computes during verification.
builder.Services.AddSingleton<Cortex.Contained.Speech.SpeakerId.IVoiceprintStore>(sp =>
    new Cortex.Contained.Agent.Host.SpeakerId.SqliteVoiceprintStore(stateRoot));
builder.Services.AddSingleton(sp => Microsoft.Extensions.Options.Options.Create(new Cortex.Contained.Speech.SpeakerId.SpeakerIdOptions()));
builder.Services.AddSingleton<Cortex.Contained.Speech.SpeakerId.FbankExtractor>();

{
    var backend = Enum.TryParse<Cortex.Contained.Speech.SpeakerId.SpeakerIdBackend>(
        builder.Configuration["SpeakerId:Backend"], ignoreCase: true, out var b)
        ? b
        : Cortex.Contained.Speech.SpeakerId.SpeakerIdBackend.Local;

    var embedderRegistered = false;

    if (backend == Cortex.Contained.Speech.SpeakerId.SpeakerIdBackend.Remote)
    {
        var endpoint = builder.Configuration["SpeakerId:RemoteEndpoint"] ?? "http://voice-id:5200";
        var modelId = builder.Configuration["SpeakerId:ModelId"] ?? "eres2netv2-base";
        var embeddingDim = int.TryParse(builder.Configuration["SpeakerId:EmbeddingDim"], out var dim) ? dim : 192;

        builder.Services.AddHttpClient("voice-id", c =>
        {
            c.BaseAddress = new Uri(endpoint);
            c.Timeout = TimeSpan.FromSeconds(5);
        });
        builder.Services.AddSingleton<Cortex.Contained.Speech.SpeakerId.ISpeakerEmbedder>(sp =>
        {
            var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
            return new Cortex.Contained.Speech.SpeakerId.HttpSpeakerEmbedder(httpFactory, "voice-id", modelId, embeddingDim, sampleRate: 16000);
        });
        embedderRegistered = true;
        Console.WriteLine($"[SpeakerId] Remote backend -> {endpoint} (model={modelId}, dim={embeddingDim}).");
    }
    else
    {
        var modelPath = builder.Configuration["SpeakerId:ModelPath"];
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            modelPath = Path.Combine(AppContext.BaseDirectory, "models", "speaker-id", "eres2netv2-base.onnx");
        }

        if (File.Exists(modelPath))
        {
            var modelId = builder.Configuration["SpeakerId:ModelId"] ?? "eres2netv2-base";
            var inputName = builder.Configuration["SpeakerId:InputName"] ?? "feats";
            var outputName = builder.Configuration["SpeakerId:OutputName"] ?? "embed";
            var embeddingDim = int.TryParse(builder.Configuration["SpeakerId:EmbeddingDim"], out var dim) ? dim : 192;

            builder.Services.AddSingleton<Cortex.Contained.Speech.SpeakerId.ISpeakerEmbedder>(sp =>
                new Cortex.Contained.Speech.SpeakerId.OnnxSpeakerEmbedder(
                    modelPath, modelId, embeddingDim, inputName, outputName,
                    sp.GetRequiredService<Cortex.Contained.Speech.SpeakerId.FbankExtractor>()));
            embedderRegistered = true;
            Console.WriteLine($"[SpeakerId] Local backend -> {modelPath} (dim={embeddingDim}).");
        }
        else
        {
            Console.WriteLine($"[SpeakerId] Voice-id disabled — Local backend chosen but no ONNX model at '{modelPath}'.");
        }
    }

    if (embedderRegistered)
    {
        // KEEP the existing orchestrator + tool registrations EXACTLY as they
        // were. They consume ISpeakerEmbedder via DI, so they don't care which
        // backend won. Just preserve the lines.
        builder.Services.AddSingleton<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator(
                sp.GetRequiredService<Cortex.Contained.Speech.SpeakerId.IVoiceprintStore>(),
                sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>>(),
                timeProvider: null,
                bridgeClientAccessor: sp.GetRequiredService<Cortex.Contained.Agent.Host.Hubs.BridgeClientAccessor>()));

        builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Tools.IConversationToolGate>(sp =>
            sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>());

        builder.Services.AddSingleton<IAgentTool>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.StartVoiceEnrollmentTool(sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>()));
        builder.Services.AddSingleton<IAgentTool>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.DeclineVoiceEnrollmentTool(sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>()));
        builder.Services.AddSingleton<IAgentTool>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.CancelVoiceEnrollmentTool(sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>()));
        builder.Services.AddSingleton<IAgentTool>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.RequestVoiceReenrollmentTool(sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>()));
        builder.Services.AddSingleton<IAgentTool>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.ConfirmVoiceReenrollmentTool(sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>()));
        builder.Services.AddSingleton<IAgentTool>(sp =>
            new Cortex.Contained.Agent.Host.SpeakerId.ForgetVoiceEnrollmentTool(sp.GetRequiredService<Cortex.Contained.Agent.Host.SpeakerId.EnrollmentOrchestrator>()));
    }
}

// These two are general tool infrastructure, NOT speaker-id-dependent: the voice-only
// gate hides the voice-enrollment tools from non-voice conversations, and the conversation
// resolver is a hard dependency of the unconditional TransferSessionTool. Registering them
// inside the embedder-gated block broke any host without a voice-id backend (caught by the
// integration tests).
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Tools.IConversationToolGate,
    Cortex.Contained.Agent.Host.Tools.VoiceOnlyToolGate>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Tools.IConversationToolGate,
    Cortex.Contained.Agent.Host.Tools.MemoryDisabledToolGate>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.SpeakerId.SpeakerIdSettingsStore>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Tools.IConversationToolGate,
    Cortex.Contained.Agent.Host.Tools.VoiceIdDisabledToolGate>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Tools.IChannelConversationResolver,
    Cortex.Contained.Agent.Host.Tools.ChannelConversationResolver>();

// --- Session timers (in-session, intent-firing) ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Reminders.SessionTimerService>(sp =>
    new Cortex.Contained.Agent.Host.Reminders.SessionTimerService(
        sp.GetRequiredService<AgentMessageChannel>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Reminders.SessionTimerService>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Tools.BuiltIn.SessionTimerTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Reminders.SessionTimerService>()));

// Shared proactive-message dispatch (used by SendMessageTool, TransferSessionTool,
// and any future tool that needs to push an agent-initiated message to a channel).
builder.Services.AddSingleton<IProactiveMessageDispatcher>(sp =>
    new ProactiveMessageDispatcher(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutbox>(),
        sp.GetRequiredService<ILogger<ProactiveMessageDispatcher>>()));

builder.Services.AddSingleton<IAgentTool>(sp =>
    new SendMessageTool(
        sp.GetRequiredService<ActiveChannelStore>(),
        sp.GetRequiredService<IProactiveMessageDispatcher>(),
        new AttachmentLoader(sandboxRoot)));

builder.Services.Configure<TransferSessionOptions>(
    builder.Configuration.GetSection("Agent:TransferSession"));
builder.Services.AddSingleton<ITopicSlicer>(sp =>
    new LlmTopicSlicer(
        sp.GetRequiredService<ILlmClient>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
        sp.GetRequiredService<ILogger<LlmTopicSlicer>>(),
        sp.GetService<IOptionsMonitor<TransferSessionOptions>>()));

builder.Services.AddSingleton<IAgentTool>(sp =>
    new TransferSessionTool(
        sp.GetRequiredService<AgentSessionStore>(),
        sp.GetRequiredService<ActiveChannelStore>(),
        sp.GetRequiredService<ITopicSlicer>(),
        () => sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IAgentRuntime>(),
        sp.GetRequiredService<IProactiveMessageDispatcher>(),
        sp.GetRequiredService<MessageStore>(),
        sp.GetRequiredService<ILogger<TransferSessionTool>>(),
        sp.GetRequiredService<IChannelConversationResolver>(),
        sp.GetRequiredService<SubagentSessionStore>()));

builder.Services.AddSingleton<IAgentTool>(sp =>
    new RevertTransferTool(
        () => sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IAgentRuntime>(),
        sp.GetRequiredService<ILogger<RevertTransferTool>>()));

// --- Memory quarantine (D10): memories created in a purged window stay hidden until reviewed ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.IMemoryCreationTimes>(sp =>
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryManagementService>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>();
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService(
        sp.GetRequiredService<IMemoryService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>()));

// --- Memory Consolidation (shared dedup logic for extraction + ingest tool + compaction) ---
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService(
        sp.GetRequiredService<ILlmClient>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>>()));

// --- Model Provider (shared between AgentRuntime and memory services/tools) ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.IModelProvider, Cortex.Contained.Agent.Host.Agent.ModelProvider>();

// --- Memory Tools ---
builder.Services.AddSingleton<IAgentTool>(sp =>
    new MemoryIngestTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>(),
        sp.GetRequiredService<IEmbeddingService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.IMessageSourceLookup>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.MemorySourceRenderer>();
builder.Services.AddSingleton<IAgentTool>(sp =>
    new MemoryGetTool(
        sp.GetRequiredService<IMemoryService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySourceRenderer>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new MemoryUpdateTool(
        sp.GetRequiredService<IMemoryService>(),
        sp.GetRequiredService<IEmbeddingService>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new MemoryDeleteTool(sp.GetRequiredService<IMemoryService>()));
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Memory.QuarantineAwareHybridSearch(
        sp.GetRequiredService<IHybridMemorySearch>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new MemorySearchTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareHybridSearch>(),
        sp.GetRequiredService<IEmbeddingService>(),
        sp.GetRequiredService<IOptionsMonitor<MemoryMcp.Core.Configuration.MemoryMcpOptions>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Reranking.IRerankStage>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySourceRenderer>()));

// --- Memory Management (wraps IMemoryService + raw SQLite listing for web UI) ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.MemoryManagementService>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.IMemoryManagementService>(
    sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryManagementService>());

// --- One-time memory source backfill (Recall page): inferred sources for memories stored before sources existed ---
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Memory.IMemorySourceMatcher>(sp =>
    new Cortex.Contained.Agent.Host.Memory.HistoryMemorySourceMatcher(sp.GetRequiredService<HistoryRecallService>(), sp.GetRequiredService<IHistoryEmbedder>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Memory.MemorySourceBackfillService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryCreationTimes>(),
    sp.GetRequiredService<IMemoryService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemorySourceMatcher>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Memory.MemorySourceBackfillService>>(),
    sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping));

// --- Recall page (Bridge): settings, status, purge preview, quarantine review ---
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Memory.QuarantineReviewService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryManagementService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexClearer>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Recall.RecallControlService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Recall.RecallSettingsStore>(),
    sp.GetRequiredService<IOptionsMonitor<HistoryOptions>>(),
    sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Reranking.RerankerOptions>>(),
    sp.GetRequiredService<IOptionsMonitor<MemoryMcpOptions>>(),
    sp.GetRequiredService<HistoryHealthReporter>(),
    () => sp.GetRequiredService<Cortex.Contained.Agent.Host.Reranking.RerankStage>().Snapshot(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineReviewService>(),
    sp.GetRequiredService<HistoryPurgeService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.EventBackfillService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Evaluation.Frozen.FrozenCorpusStore>()));

// --- Automatic Memory Extraction (hosted background service with Channel<T> queue) ---
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Memory.MemoryExtractionService(
        sp.GetRequiredService<ILlmClient>(),
        sp.GetRequiredService<IEmbeddingService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Memory.MemoryExtractionService>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.AgentMetrics>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMessageSourceLookup>()));
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryExtractionService>());

// --- Maintenance Store (tracks nightly task run history for catch-up after downtime) ---
builder.Services.AddSingleton(new Cortex.Contained.Agent.Host.Memory.MaintenanceStore(stateRoot));

// --- Memory Compaction (periodic dedup sweep, configurable via "MemoryCompaction" section) ---
builder.Services.Configure<Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions.SectionName));

builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Memory.MemoryCompactionService(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryManagementService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryExtractionService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>(),
        sp.GetRequiredService<IOptions<Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions>>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Memory.MemoryCompactionService>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        () => sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>()().Enabled));
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryCompactionService>());

// --- Nightly consolidation (docs/consolidation.md): one owner-zone, resumable, budgeted maintenance job ---
builder.Services.Configure<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions.SectionName));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Consolidation.ConsolidationSettingsStore(
    Path.Combine(stateRoot, "consolidation-settings.json"),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.ConsolidationSettingsStore>>()));
builder.Services.AddSingleton(sp =>
{
    var consolidationOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>();
    var consolidationSettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationSettingsStore>();
    return new Cortex.Contained.Agent.Host.Consolidation.ConsolidationSettingsProvider(
        () => consolidationOptions.CurrentValue,
        () => consolidationSettings.Current);
});
builder.Services.AddSingleton<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(sp =>
{
    var provider = sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationSettingsProvider>();
    return () => provider.Current;
});
builder.Services.AddSingleton(_ => new Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IEventQuery>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton(sp =>
{
    var consolidationOptions = sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>();
    var codingSessions = sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>();
    var subagents = sp.GetRequiredService<SubagentRunnerRegistry>();
    return new Cortex.Contained.Agent.Host.Consolidation.AgentActivity(
        sp.GetRequiredService<AgentRuntime>(),
        sp.GetRequiredService<MessageStore>(),
        () => subagents.ActiveCount,
        since => codingSessions.ListAll().Any(s => s.EndedAt is null && s.LastActivityAt > since),
        () => consolidationOptions().QuietMinutes,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<IStorageState>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IAgentActivity>(sp =>
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.AgentActivity>());
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm(
    sp.GetRequiredService<ILlmClient>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
    sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationHook>(sp =>
{
    var compaction = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryCompactionService>();
    var compactionOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Memory.MemoryCompactionOptions>>();
    return new Cortex.Contained.Agent.Host.Consolidation.DelegateConsolidationHook(
        "memory_compaction",
        async (date, ct) => compactionOptions.CurrentValue.Enabled ? (await compaction.RunTrackedAsync(date, ct).ConfigureAwait(false)).Merged : 0);
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationHook>(sp =>
{
    var maintenance = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>();
    return new Cortex.Contained.Agent.Host.Consolidation.DelegateConsolidationHook(
        "maintenance_runs_purged",
        (_, _) => Task.FromResult(maintenance.PurgeOldRuns()));
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IReviewSource>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IRuleTargetFiles>(_ => new Cortex.Contained.Agent.Host.Consolidation.RuleTargetFiles(
    selfNotesStore,
    new Cortex.Contained.Agent.Host.Consolidation.SkillFileWriter(Path.Combine(sandboxRoot, "skills")),
    skillRegistry));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IRefTrust>(sp => new Cortex.Contained.Agent.Host.Consolidation.RefTrustResolver(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMessageSourceLookup>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Consolidation.RuleProposalApplier(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleTargetFiles>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.RuleProposalApplier>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationHook>(sp => new Cortex.Contained.Agent.Host.Consolidation.ProposalExpiryHook(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(),
    sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp => new Cortex.Contained.Agent.Host.Consolidation.HooksStep(
    sp.GetServices<Cortex.Contained.Agent.Host.Consolidation.IConsolidationHook>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.HooksStep>>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp =>
{
    var memories = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService>();
    var quarantine = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>();
    var memorySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>();
    return new Cortex.Contained.Agent.Host.Consolidation.MemoryHygieneStep(
        new Cortex.Contained.Agent.Host.Consolidation.MemoryHygieneSource(
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryManagementService>(),
            memories),
        new Cortex.Contained.Agent.Host.Consolidation.MemoryInvalidator(
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>(),
            memories),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>(),
        ct => quarantine.GetQuarantinedIdsAsync(ct),
        () => memorySettings.IsMemoryEnabled,
        sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.MemoryHygieneStep>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp =>
{
    var memories = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService>();
    var quarantine = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>();
    var memorySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>();
    var consolidation = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService>();
    Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined = ct => quarantine.GetQuarantinedIdsAsync(ct);
    return new Cortex.Contained.Agent.Host.Consolidation.MemoryVerifyStep(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IReviewSource>(),
        new Cortex.Contained.Agent.Host.Consolidation.VerifyCandidateFinder(
            new Cortex.Contained.Agent.Host.Consolidation.MemoryVerifySource(
                memories,
                sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareHybridSearch>())),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRefTrust>(),
        new Cortex.Contained.Agent.Host.Consolidation.MemoryVerifyWriter(
            consolidation,
            memories,
            new Cortex.Contained.Agent.Host.Consolidation.MemoryInvalidator(consolidation, memories),
            quarantined),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>(),
        quarantined,
        () => memorySettings.IsMemoryEnabled,
        sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.MemoryVerifyStep>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexSource>(sp =>
{
    var quarantine = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>();
    return new Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexSource(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryManagementService>(),
        ct => quarantine.GetQuarantinedIdsAsync(ct));
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexPruner>(sp => new Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexPruner(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexSource>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexStore>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexPruner>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp =>
{
    var memorySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>();
    return new Cortex.Contained.Agent.Host.Consolidation.MemoryIndexStep(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexSource>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm>(),
        () => memorySettings.IsMemoryEnabled,
        sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.MemoryIndexStep>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp =>
{
    var compactionConfig = sp.GetRequiredService<IOptionsMonitor<ConversationCompactionConfig>>();
    var rewriter = new Cortex.Contained.Agent.Host.Agent.Context.Digest.DigestRewriter(
        sp.GetRequiredService<IConversationDigestStore>(),
        new Cortex.Contained.Agent.Host.Agent.Context.Digest.DigestMerger(
            sp.GetRequiredService<ILlmClient>(),
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventQuery>(),
        () => compactionConfig.CurrentValue.MaxDigestChars,
        sp.GetRequiredService<TimeProvider>());
    return new Cortex.Contained.Agent.Host.Consolidation.DigestRefreshStep(
        sp.GetRequiredService<AgentRuntime>(),
        rewriter,
        sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
        () => compactionConfig.CurrentValue.MaxDigestChars,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.DigestRefreshStep>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp => new Cortex.Contained.Agent.Host.Consolidation.RuleReviewStep(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IReviewSource>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventQuery>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleTargetFiles>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.RuleReviewStep>>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(sp => new Cortex.Contained.Agent.Host.Consolidation.RuleCurateStep(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleTargetFiles>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRefTrust>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.RuleProposalApplier>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationLlm>(),
    sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.RuleCurateStep>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Consolidation.ConsolidationRunner(
    sp.GetServices<Cortex.Contained.Agent.Host.Consolidation.IConsolidationStep>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IAgentActivity>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationEventRecorder>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.ConsolidationRunner>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationMetrics>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Consolidation.NightlyConsolidationService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationRunner>(),
    sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Consolidation.NightlyConsolidationService>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.NightlyConsolidationService>());
builder.Services.AddSingleton(sp =>
{
    var consolidationOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>();
    var maintenance = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MaintenanceStore>();
    var nightly = sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.NightlyConsolidationService>();
    return new Cortex.Contained.Agent.Host.Consolidation.ConsolidationControlService(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleTargetFiles>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.RuleProposalApplier>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMessageSourceLookup>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.ConsolidationSettingsStore>(),
        () => consolidationOptions.CurrentValue,
        sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
        () => maintenance.GetLatestRun(Cortex.Contained.Agent.Host.Consolidation.ConsolidationRunner.TaskName),
        nightly.RequestRunNow,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().ZoneLabel);
});

// --- Scheduler ---
// Each run gets the memories relevant to its goal, looked up fresh (the subagent recall), only for tasks created on a
// private channel while memory is on; the memory stack is resolved at the first run, not at startup.
builder.Services.AddSingleton<IScheduledTaskRecall>(sp =>
{
    var memorySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>();
    return new ScheduledTaskMemoryRecall(
        () => new Cortex.Contained.Agent.Host.Agent.GoalMemoryRecall(
            sp.GetRequiredService<ILlmClient>(),
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService>(),
            sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Agent.GoalMemoryRecall>>()),
        () => memorySettings.IsMemoryEnabled,
        origin => sp.GetRequiredService<Func<WorkingMemoryOptions>>()().IsPrivateChannel(origin),
        sp.GetRequiredService<ILogger<ScheduledTaskMemoryRecall>>());
});
builder.Services.AddSingleton(sp =>
    new SchedulerService(
        sp.GetRequiredService<AgentMessageChannel>(),
        stateRoot,
        sp.GetRequiredService<ILogger<SchedulerService>>(),
        memoryRecall: sp.GetRequiredService<IScheduledTaskRecall>(),
        ownerZone: sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone));

builder.Services.AddSingleton<IAgentTool>(sp =>
    new ScheduleTaskTool(
        sp.GetRequiredService<SchedulerService>(),
        sp.GetRequiredService<ActiveChannelStore>(),
        channelId => sp.GetRequiredService<Func<WorkingMemoryOptions>>()().IsPrivateChannel(channelId)));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new ListTasksTool(sp.GetRequiredService<SchedulerService>()));

// --- Async Sub-Agent Infrastructure ---
builder.Services.AddSingleton(sp =>
    new SubagentSessionStore(
        stateRoot,
        sp.GetRequiredService<ILogger<SubagentSessionStore>>()));
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IOptionsMonitor<AgentConfig>>().CurrentValue;
    return new SubagentRunnerRegistry(
        config.MaxConcurrentSubagents,
        sp.GetRequiredService<ILogger<SubagentRunnerRegistry>>());
});

// Generic, content-free subagent worker-pool observability (no prompt/message/result/eval
// content). Self-wires an AgentMetrics provider on construction so /health picks up live
// subagent-pool counts.
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Agent.SubagentObservabilityService(
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<SubagentRunnerRegistry>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.AgentMetrics>(),
        sp.GetRequiredService<TimeProvider>()));

// The executor builds worker context and drives the registered runner; the coordinator owns
// claiming, atomic concurrency admission, terminal persistence, requeue-on-shutdown, and readiness.
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.ISubagentExecutor>(sp =>
    new Cortex.Contained.Agent.Host.Agent.SubagentExecutor(
        sp.GetRequiredService<SubagentRunnerRegistry>(),
        sp.GetRequiredService<ILlmClient>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
        stateRoot,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Agent.SubagentExecutor>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.QuarantineAwareMemoryService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SkillRegistry>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SystemPromptStore>()));

builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>(sp =>
{
    var llmClient = sp.GetRequiredService<ILlmClient>();
    var modelProvider = sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>();
    var agentConfig = sp.GetRequiredService<IOptionsMonitor<AgentConfig>>();
    var subagentStore = sp.GetRequiredService<SubagentSessionStore>();
    var todoStore = sp.GetRequiredService<InMemoryTodoStore>();
    var timeProvider = sp.GetRequiredService<TimeProvider>();
    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var runnerLogger = loggerFactory.CreateLogger<SubagentRunner>();

    // ToolRegistry is resolved LAZILY (on first subagent dispatch), never during coordinator
    // construction. ToolRegistry aggregates every IAgentTool — including SubAgentStart/Send/StopTool,
    // which each depend on this coordinator — so resolving it here would form a construction-time
    // cycle (coordinator -> ToolRegistry -> SubAgent*Tool -> coordinator) that hangs host startup
    // before Kestrel binds. Deferring it to the runner factory breaks the cycle: by the time a
    // subagent is dispatched, the coordinator singleton is already fully built and cached.
    Func<SubagentTask, SubagentRunner> runnerFactory = task =>
    {
        var runner = new SubagentRunner(
            llmClient, sp.GetRequiredService<ToolRegistry>(), agentConfig.CurrentValue.MaxSubagentRounds,
            runnerLogger, subagentStore, task.TaskId, modelProvider, todoStore,
            transientStreamRetries: agentConfig.CurrentValue.SubagentTransientStreamRetries,
            ownerClock: sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>());

        if (!string.IsNullOrWhiteSpace(task.Goal))
        {
            var budget = GoalBudget.Rehydrate(
                new GoalBudgetConsumed(task.GoalConsumedElapsed, task.GoalConsumedContinuations),
                timeProvider,
                task.GoalMaxDuration,
                task.GoalMaxContinuations);

            runner.SetSupervisor(new AutonomySupervisor(
                task.Goal,
                budget,
                new CompletionJudge(
                    llmClient,
                    modelProvider,
                    loggerFactory.CreateLogger<CompletionJudge>()),
                new StuckDetector(),
                new AssumptionLedger(),
                loggerFactory.CreateLogger<AutonomySupervisor>()));
        }

        return runner;
    };

    return new Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator(
        subagentStore,
        sp.GetRequiredService<SubagentRunnerRegistry>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.ISubagentExecutor>(),
        runnerFactory,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SubagentMessageRouter>(),
        loggerFactory.CreateLogger<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>(),
        backstopTickInterval: null,
        // Cascade: a finishing subagent's coda sessions are ended with it. Nothing else does
        // this — the Bridge job object only reaps when the Bridge dies.
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.ICodingAgent>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Coding.CodingAgentSessionStore>());
});
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>());

builder.Services.AddSingleton<IAgentTool>(sp =>
    new SubAgentStartTool(
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>(),
        sp.GetRequiredService<ILogger<SubAgentStartTool>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new SubAgentReadTool(
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<ILogger<SubAgentReadTool>>(),
        sp.GetRequiredService<InMemoryTodoStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new SubAgentSetGoalTool(
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<SubagentRunnerRegistry>(),
        sp.GetRequiredService<ILlmClient>(),
        sp.GetRequiredService<IModelProvider>(),
        sp.GetRequiredService<ILoggerFactory>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<SubAgentSetGoalTool>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new SubAgentSendTool(
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<SubagentRunnerRegistry>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>(),
        sp.GetRequiredService<ILogger<SubAgentSendTool>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new SubAgentStopTool(
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<SubagentRunnerRegistry>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>(),
        sp.GetRequiredService<ILogger<SubAgentStopTool>>()));

// --- Todo List Infrastructure ---
builder.Services.AddSingleton(sp =>
    new SqliteTodoStore(
        stateRoot,
        sp.GetRequiredService<ILogger<SqliteTodoStore>>()));
builder.Services.AddSingleton(sp =>
    new InMemoryTodoStore(
        sp.GetRequiredService<ILogger<InMemoryTodoStore>>()));
builder.Services.AddSingleton(sp =>
    new TodoStoreResolver(
        sp.GetRequiredService<SqliteTodoStore>(),
        sp.GetRequiredService<InMemoryTodoStore>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new TodosWriteTool(
        sp.GetRequiredService<TodoStoreResolver>(),
        sp.GetRequiredService<ILogger<TodosWriteTool>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new TodosReadTool(
        sp.GetRequiredService<TodoStoreResolver>(),
        sp.GetRequiredService<ILogger<TodosReadTool>>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new TodosDeleteTool(
        sp.GetRequiredService<TodoStoreResolver>(),
        sp.GetRequiredService<ILogger<TodosDeleteTool>>()));

// --- MCP plugin gateway + dynamic tool store ---
// The Bridge (MCP host) pushes a namespaced tool catalog; McpToolStore holds the
// dynamic mcp__server__tool proxies, which ToolRegistry merges with its static tools.
builder.Services.AddOptions<Cortex.Contained.Agent.Host.Mcp.McpGatewayOptions>()
    .Bind(builder.Configuration.GetSection("Mcp"));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Mcp.IMcpGateway>(sp =>
    new Cortex.Contained.Agent.Host.Mcp.SignalRMcpGateway(
        sp.GetRequiredService<BridgeClientAccessor>(),
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Cortex.Contained.Agent.Host.Mcp.McpGatewayOptions>>().Value,
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<Cortex.Contained.Agent.Host.Mcp.SignalRMcpGateway>()));
builder.Services.AddSingleton(sp =>
    new Cortex.Contained.Agent.Host.Mcp.McpToolStore(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Mcp.IMcpGateway>(),
        sp.GetRequiredService<ILoggerFactory>()));

// Native MCP action tools: follow up on approval-gated mutations by action id — the safe
// alternative to ever repeating a mutating MCP tool call.
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Mcp.McpActionStatusTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Mcp.IMcpGateway>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<Cortex.Contained.Agent.Host.Mcp.McpActionStatusTool>()));
builder.Services.AddSingleton<IAgentTool>(sp =>
    new Cortex.Contained.Agent.Host.Mcp.McpActionCancelTool(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Mcp.IMcpGateway>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<Cortex.Contained.Agent.Host.Mcp.McpActionCancelTool>()));

builder.Services.AddSingleton<ToolRegistry>();

builder.Services.AddSingleton<BridgeClientAccessor>();
builder.Services.AddSingleton<ActiveChannelStore>();

// --- Image aging (ContextManager) ---
builder.Services.Configure<ImageAgingConfig>(
    builder.Configuration.GetSection("Agent:ImageAging"));
builder.Services.AddSingleton<IPostConfigureOptions<ImageAgingConfig>,
    Cortex.Contained.Agent.Host.Memory.ImageAgingPostConfigure>();
builder.Services.AddSingleton<IOptionsChangeTokenSource<ImageAgingConfig>,
    Cortex.Contained.Agent.Host.Memory.MemorySettingsChangeTokenSource<ImageAgingConfig>>();
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.IImageDescriber,
    Cortex.Contained.Agent.Host.Agent.LlmImageDescriber>();

// --- Conversation compaction (AgentRuntime.CompactConversationAsync) ---
builder.Services.Configure<ConversationCompactionConfig>(
    builder.Configuration.GetSection("Agent:ConversationCompaction"));
builder.Services.AddSingleton<IPostConfigureOptions<ConversationCompactionConfig>,
    Cortex.Contained.Agent.Host.Memory.ConversationCompactionPostConfigure>();
builder.Services.AddSingleton<IOptionsChangeTokenSource<ConversationCompactionConfig>,
    Cortex.Contained.Agent.Host.Memory.MemorySettingsChangeTokenSource<ConversationCompactionConfig>>();

// --- Context compiler part A: per-call state tail (docs/context-compiler.md) ---
builder.Services.Configure<StateSnapshotConfig>(builder.Configuration.GetSection("Agent:StateSnapshot"));
builder.Services.AddSingleton<IStateProjection>(_ => new ClockProjection());
builder.Services.AddSingleton<IStateProjection>(sp => new DeliveriesProjection(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton<IStateProjection>(sp =>
{
    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
    return new ReplyGroundingProjection(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        () => groundingOptions.CurrentValue,
        sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>(),
        sp.GetRequiredService<IStorageState>());
});
builder.Services.AddSingleton<IStateProjection>(sp => new NotificationsProjection(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton<IStateProjection>(sp => new ScheduledTasksProjection(
    sp.GetRequiredService<SchedulerService>(),
    sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>()));
builder.Services.AddSingleton<IStateProjection>(sp => new SubagentsProjection(
    sp.GetRequiredService<SubagentSessionStore>(),
    sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>()));
builder.Services.AddSingleton<IStateProjection>(sp => new PlansProjection(
    sp.GetRequiredService<TodoStoreResolver>().PersistentStore,
    sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>()));
builder.Services.AddSingleton<IStateProjection>(sp => new ProposalsProjection(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Consolidation.IRuleProposalStore>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton(sp => new StateSnapshotBuilder(
    sp.GetServices<IStateProjection>(),
    sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<StateSnapshotBuilder>>()));

// --- Working memory (Phase 3, docs/working-memory.md): shared threads + Part B + cache/tail switches, all runtime-switchable ---
builder.Services.Configure<WorkingMemoryOptions>(builder.Configuration.GetSection(WorkingMemoryOptions.SectionName));
builder.Services.AddSingleton(sp => new ExperimentSettingsStore(
    Path.Combine(stateRoot, "experiments-settings.json"),
    sp.GetRequiredService<ILogger<ExperimentSettingsStore>>()));
builder.Services.AddSingleton(sp =>
{
    var baseline = sp.GetRequiredService<IOptionsMonitor<WorkingMemoryOptions>>();
    var overrides = sp.GetRequiredService<ExperimentSettingsStore>();
    return new ExperimentSettingsProvider(() => baseline.CurrentValue, () => overrides.Current);
});
builder.Services.AddSingleton<Func<WorkingMemoryOptions>>(sp =>
{
    var provider = sp.GetRequiredService<ExperimentSettingsProvider>();
    return () => provider.Current;
});
builder.Services.AddSingleton<IWorkingMemoryStore>(sp =>
{
    var messageStore = sp.GetRequiredService<MessageStore>();
    var effectiveOptions = sp.GetRequiredService<Func<WorkingMemoryOptions>>();
    messageStore.WorkingMemoryEnabled = () => effectiveOptions().Enabled;
    return messageStore;
});
builder.Services.AddSingleton<IWorkingMemoryReflector>(sp => new WorkingMemoryReflector(
    sp.GetRequiredService<ILlmClient>(),
    sp.GetRequiredService<IModelProvider>(),
    sp.GetRequiredService<Func<WorkingMemoryOptions>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
    sp.GetRequiredService<ILogger<WorkingMemoryReflector>>()));
builder.Services.AddSingleton(sp => new WorkingMemoryService(
    sp.GetRequiredService<IWorkingMemoryStore>(),
    sp.GetRequiredService<IWorkingMemoryReflector>(),
    sp.GetRequiredService<Func<WorkingMemoryOptions>>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<WorkingMemoryService>>()));
builder.Services.AddSingleton<IWorkingMemoryRuntime>(sp => sp.GetRequiredService<WorkingMemoryService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkingMemoryService>());
builder.Services.AddSingleton(sp => new WorkingMemoryTail(
    sp.GetRequiredService<IWorkingMemoryStore>(),
    sp.GetRequiredService<Func<WorkingMemoryOptions>>(),
    sp.GetRequiredService<ILogger<WorkingMemoryTail>>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexSection(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexStore>(),
    channelId => sp.GetRequiredService<Func<WorkingMemoryOptions>>()().IsPrivateChannel(channelId),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexSection>>(),
    sp.GetRequiredService<IStorageState>()));

// --- Rich system prompt (replay setting S1, experiment switch richSystemPrompt): every memory title + the full skills ---
// One generation counter is invalidated by every change that must reach the prompt (deletes, title edits, index clears,
// purges, skill writes, the nightly memory_index step, the switch going on); the snapshot is rebuilt lazily on the next turn.
builder.Services.AddSingleton(sp =>
{
    var generation = new Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration(
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>>());
    skillRegistry.Changed += (_, _) => generation.Invalidate(Cortex.Contained.Agent.Host.RichPrompt.RichPromptRefreshReasons.SkillChange);
    return generation;
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Agent.ISkillVetter>(sp => new Cortex.Contained.Agent.Host.Agent.SkillVetter(
    sp.GetRequiredService<Cortex.Contained.Contracts.Llm.ILlmClient>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
    sp.GetRequiredService<Func<Cortex.Contained.Agent.Host.Consolidation.ConsolidationOptions>>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Agent.SkillVetter>>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Agent.SkillVerdictStore(
    Path.Combine(stateRoot, "skill-verdicts.json"),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Agent.SkillVerdictStore>>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.RichPrompt.IRichPromptSource>(sp =>
{
    var quarantine = sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryQuarantine>();
    return new Cortex.Contained.Agent.Host.RichPrompt.RichPromptSource(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.IMemoryManagementService>(),
        ct => quarantine.GetQuarantinedIdsAsync(ct),
        skillRegistry,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.ISkillVetter>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SkillVerdictStore>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.RichPrompt.RichPromptSource>>(),
        sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().ApplicationStopping);
});
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.RichPrompt.RichPromptSnapshot(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.IRichPromptSource>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.RichPrompt.RichPromptSnapshot>>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.RichPrompt.RichSystemPromptSection(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptSnapshot>(),
    () => sp.GetRequiredService<Func<WorkingMemoryOptions>>()().RichSystemPrompt,
    channelId => sp.GetRequiredService<Func<WorkingMemoryOptions>>()().IsPrivateChannel(channelId),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexControlService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexStore>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexControlService>>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.MemoryIndex.IMemoryIndexClearer>(sp =>
    sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexControlService>());
builder.Services.AddSingleton(sp => new WorkingMemoryControlService(
    sp.GetRequiredService<IWorkingMemoryStore>(),
    sp.GetRequiredService<IWorkingMemoryRuntime>(),
    sp.GetRequiredService<ExperimentSettingsStore>(),
    sp.GetRequiredService<Func<WorkingMemoryOptions>>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichPromptGeneration>()));

builder.Services.AddSingleton(sp =>
    new AgentRuntime(
        sp.GetRequiredService<AgentSessionStore>(),
        sp.GetRequiredService<ILlmClient>(),
        sp.GetRequiredService<ToolRegistry>(),
        sp.GetRequiredService<SessionConfig>(),
        sp.GetRequiredService<AgentMessageChannel>(),
        sp.GetRequiredService<BridgeClientAccessor>(),
        sp.GetRequiredService<ActiveChannelStore>(),
        sp.GetRequiredService<IHttpClientFactory>(),
        sandboxRoot,
        stateRoot,
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<AgentRuntime>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IModelProvider>(),
        sp.GetRequiredService<IOptionsMonitor<ImageAgingConfig>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemoryExtractionService>(),
        sp.GetRequiredService<IMemoryService>(),
        sp.GetRequiredService<IEmbeddingService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Storage.MessageStore>(),
        sp.GetRequiredService<SubagentSessionStore>(),
        sp.GetRequiredService<TodoStoreResolver>(),
        selfNotesStore,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SystemPromptStore>(),
        skillRegistry,
        imageDescriber: sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.IImageDescriber>(),
        compactionOptions: sp.GetRequiredService<IOptionsMonitor<ConversationCompactionConfig>>(),
        metrics: sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.AgentMetrics>(),
        loggerFactory: sp.GetRequiredService<ILoggerFactory>(),
        memorySettingsStore: sp.GetRequiredService<Cortex.Contained.Agent.Host.Memory.MemorySettingsStore>(),
        subagentRegistry: sp.GetRequiredService<SubagentRunnerRegistry>(),
        // Loop-back edge of the at-least-once protocol: releasing a completion notification
        // must wake the coordinator's dispatch loop so it re-scans and redelivers.
        wakeSubagentCoordinator: sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.SubagentExecutionCoordinator>().SignalWorkAvailable,
        reasoningEffort: sp.GetRequiredService<IOptions<AgentConfig>>().Value.ReasoningEffort,
        deliveries: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>(),
        deliveryReports: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.DeliveryReportBuilder>(),
        historyTools: sp.GetRequiredService<Cortex.Contained.Agent.Host.History.HistoryToolsSwitch>(),
        ownerClock: sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>(),
        stateSnapshots: sp.GetRequiredService<StateSnapshotBuilder>(),
        digests: sp.GetRequiredService<IConversationDigestStore>(),
        outbox: sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutbox>(),
        replyRuleOptions: sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Agent.ReplyRuleOptions>>(),
        replyOutcomes: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>(),
        notificationsGoverned: () =>
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>().Current.Enabled
            && sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>().CurrentValue.Enabled,
        evidenceCapture: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture>(),
        subagentEvidence: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.SubagentEvidenceIndex>(),
        workingMemory: sp.GetRequiredService<IWorkingMemoryRuntime>(),
        workingMemoryTail: sp.GetRequiredService<WorkingMemoryTail>(),
        memoryIndex: sp.GetRequiredService<Cortex.Contained.Agent.Host.MemoryIndex.MemoryIndexSection>(),
        richPrompt: sp.GetRequiredService<Cortex.Contained.Agent.Host.RichPrompt.RichSystemPromptSection>()));
builder.Services.AddSingleton<IAgentRuntime>(sp => sp.GetRequiredService<AgentRuntime>());

// Bootstrap context store removed — replaced by self-notes

// --- Consumer loop (processes enqueued messages) + session snapshot persistence ---
builder.Services.AddSingleton<IHostedService>(sp =>
    new AgentProcessingService(
        sp.GetRequiredService<IAgentRuntime>(),
        sp.GetRequiredService<AgentSessionStore>(),
        stateRoot,
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<AgentProcessingService>(),
        storageEncryption,
        sp.GetRequiredService<StorageKeyRing>(),
        TimeSpan.FromSeconds(storageOptions.KeyWaitSeconds),
        digestMigration: sp.GetRequiredService<DigestMigration>()));

var app = builder.Build();
// --- Wire the sandbox security-audit hook so blocked escape attempts are always logged,
//     even when a tool's own catch(ArgumentException) swallows the exception. ---
{
    var sandboxAuditLogger = app.Services.GetRequiredService<ILoggerFactory>()
        .CreateLogger("Cortex.Contained.Agent.Host.Tools.SandboxPathResolver");
    var logSandboxEscapeBlocked = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(1801, "SandboxEscapeBlocked"),
        "Sandbox escape attempt blocked: {Reason}");
    Cortex.Contained.Agent.Host.Tools.SandboxPathResolver.EscapeAudit =
        reason => logSandboxEscapeBlocked(sandboxAuditLogger, reason, null);
}

// The process-wide SQLite engine is SQLite3 Multiple Ciphers (SQLite3MC.PCLRaw.bundle). It cannot
// open a SQLCipher-encrypted memory.db with default settings, so refuse that configuration loudly
// before the memory store opens memory.db.
var sqliteCapabilities = Cortex.Contained.Agent.Host.History.SqliteRuntimeInfo.Capabilities;
Log.Information(
    "SQLite runtime {SqliteVersion}; history index supported: {Supported}",
    sqliteCapabilities.Version,
    sqliteCapabilities.SupportsHistoryIndex);
if (app.Services.GetRequiredService<IOptions<MemoryMcpOptions>>().Value.Encryption.Enabled)
{
    throw new InvalidOperationException(
        "MemoryMcp:Encryption:Enabled is not supported by the Agent Host: its SQLite engine (SQLite3 Multiple Ciphers) cannot open SQLCipher databases. Storage:EncryptAtRest (or the Bridge Storage page) encrypts memory.db and the memory files with the tenant key.");
}

// --- Initialize Memory Store (creates SQLite schema + data directories) ---
using (var scope = app.Services.CreateScope())
{
    var memoryStore = scope.ServiceProvider.GetRequiredService<IMemoryStore>();
    await memoryStore.InitializeAsync().ConfigureAwait(false);
}

        if (app.Services.GetRequiredService<IOptions<MemoryMcpOptions>>().Value.Search.Validate() is { Count: > 0 } memorySearchErrors)
        {
            throw new InvalidOperationException("Invalid memory search configuration: " + string.Join(" ", memorySearchErrors));
        }

if (app.Services.GetRequiredService<IOptions<Cortex.Contained.Agent.Host.Reranking.RerankerOptions>>().Value.Validate() is { Count: > 0 } rerankerErrors)
{
    throw new InvalidOperationException("Invalid reranker configuration: " + string.Join(" ", rerankerErrors));
}

// Working memory: fail fast on a bad configuration (the owner's runtime switches cannot violate these bounds).
app.Services.GetRequiredService<IOptions<WorkingMemoryOptions>>().Value.EnsureValid();

// Queued/recovered subagent tasks are now dispatched by SubagentExecutionCoordinator (a hosted
// service) once Bridge + credentials + MCP-catalog readiness are all signaled — no startup call here.

// Ollama model check/pull runs in the background so it doesn't block startup.
// Memory tools will gracefully fail until the model is available.
_ = Task.Run(async () =>
{
    var memoryOpts = app.Services.GetRequiredService<IOptions<MemoryMcpOptions>>().Value;
    var ollamaEndpoint = new Uri(memoryOpts.Ollama.Endpoint);
    var modelName = memoryOpts.Ollama.Model;

    // Give Ollama a moment to start (it may still be initialising).
    await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

    try
    {
        using var ollamaClient = new OllamaApiClient(ollamaEndpoint);
        if (await ollamaClient.IsRunningAsync().ConfigureAwait(false))
        {
            var localModels = await ollamaClient.ListLocalModelsAsync().ConfigureAwait(false);
            var modelFound = localModels.Any(m =>
                string.Equals(m.Name, modelName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(m.Name, modelName + ":latest", StringComparison.OrdinalIgnoreCase) ||
                m.Name.StartsWith(modelName + ":", StringComparison.OrdinalIgnoreCase));

            if (!modelFound)
            {
                Log.Information("Embedding model '{Model}' not found locally. Pulling from Ollama...", modelName);
                await foreach (var status in ollamaClient.PullModelAsync(modelName).ConfigureAwait(false))
                {
                    // Consume the pull progress stream until complete
                }

                Log.Information("Successfully pulled embedding model '{Model}'.", modelName);
            }
            else
            {
                Log.Information("Embedding model '{Model}' is available.", modelName);
            }
        }
        else
        {
            Log.Warning(
                "Ollama is not reachable at {Endpoint}. Memory tools will fail until Ollama is available with model '{Model}'.",
                ollamaEndpoint, modelName);
        }
    }
    catch (Exception ex)
    {
        Log.Warning(ex,
            "Failed to check/pull Ollama model '{Model}' at startup. Memory tools may not work until the model is available.",
            modelName);
    }
});

// --- Health endpoint (unauthenticated) ---
app.MapGet("/health", async (ToolRegistry toolRegistry, AgentSessionStore sessionStore, HistoryHealthReporter historyHealth, Cortex.Contained.Agent.Host.Reranking.RerankStage rerankStage, StorageEncryptionService storageEncryptionService, CancellationToken cancellationToken) =>
{
    var toolCount = toolRegistry.Count;
    var sessionCount = sessionStore.GetAll().Count;
    var healthy = toolCount > 0;
    var history = await historyHealth.SnapshotAsync(cancellationToken).ConfigureAwait(false);
    var reranker = rerankStage.Snapshot();
    var storage = storageEncryptionService.GetHealth();

    return Results.Ok(new
    {
        healthy,
        timestamp = DateTimeOffset.UtcNow,
        version = typeof(AgentHub).Assembly.GetName().Version?.ToString() ?? "0.0.0",
        subsystems = new
        {
            toolRegistry = new { status = toolCount > 0 ? "ok" : "degraded", toolCount },
            sessionStore = new { status = "ok", sessionCount },
            history = new
            {
                status = history.Halted || history.PendingErasureTasks > 0 || history.Storage != "open" ? "degraded" : "ok",
                history.Storage,
                history.Enabled,
                history.ToolsEnabled,
                history.SqliteVersion,
                history.Generation,
                history.BuildComplete,
                history.BuildInProgress,
                history.CheckpointLag,
                history.JournalBacklog,
                history.Halted,
                history.LastError,
                history.PendingErasureTasks,
                history.PendingErasureSteps,
                history.MaintenancePendingTasks,
                dense = history.Dense,
            },
            // Optional subsystem: a degraded reranker never makes the agent unhealthy (searches keep the fused order).
            reranker = new
            {
                status = !reranker.Enabled ? "off" : reranker.State == "ok" ? "ok" : "degraded",
                reranker.Enabled,
                reranker.State,
                reranker.ConsecutiveFailures,
                reranker.CircuitOpenUntil,
                reranker.LastError,
                reranker.LastLatencyMs,
                reranker.LastCallAt,
            },
            // Encryption at rest: mode and whether the encrypted stores are open (no fingerprints, no paths).
            storage = new
            {
                status = storage.Status,
                storage.EncryptAtRest,
                storage.Source,
                storage.RestartPending,
                key = storage.KeyState,
                messages = storage.MessagesState,
                memory = storage.MemoryState,
            },
        },
    });
});

app.MapGet("/", () => "Cortex Agent Host is running.");

// --- SignalR Hub ---
app.UseAuthentication();
app.UseAuthorization();
app.MapHub<AgentHub>("/hub/agent");

app.Run();
