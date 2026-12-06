using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Llm;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>DI wiring of the replay evaluation (called from <see cref="EvaluationRegistration.AddEvaluation"/>).</summary>
internal static class ReplayRegistration
{
    /// <summary>
    /// Binds <c>Evaluation:Replay</c> WITHOUT validating it: nothing may read the options while a hub is activated, and an
    /// invalid setting must never break the Bridge-to-agent calls that have nothing to do with the replay. Every place
    /// where the replay acts calls <see cref="ReplayOptions.Validate"/> and refuses with its message.
    /// </summary>
    internal static void AddReplayOptions(IServiceCollection services, IConfiguration configuration) =>
        services.AddOptions<ReplayOptions>().Bind(configuration.GetSection(ReplayOptions.SectionName));

    public static void AddReplay(IServiceCollection services, StorageEncryptionContext encryption, IConfiguration configuration)
    {
        // The list options (Models, PrivateChannels) start empty and fall back to their defaults through
        // ReplayOptions.Effective*: binding appends to a pre-filled list, so a configured list could never replace the
        // defaults (or narrow the private channels). A bad configuration is rejected when the options are first read.
        AddReplayOptions(services, configuration);

        services.AddSingleton(sp => new ReplayRunStore(
            Path.Combine(encryption.Layout.EvaluationDirectory, "replay"),
            EvaluationJobService.ProtectionFor(encryption, sp.GetRequiredService<StorageKeyRing>())));
        services.AddSingleton(sp => new ReplayCorpusReader(sp.GetRequiredService<MessageStore>(), sp.GetService<IEventQuery>()));
        services.AddSingleton(sp => Runner(sp));
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptionsMonitor<ReplayOptions>>();
            var corpus = sp.GetRequiredService<ReplayCorpusReader>();
            return new ReplayEvaluationApi(
                sp.GetRequiredService<ReplayRunStore>(),
                sp.GetRequiredService<EvaluationJobService>(),
                corpus,
                new ReplaySessionFinder(corpus, TopicSearch(sp), () => TimeSpan.FromMinutes(Math.Max(1, options.CurrentValue.SessionGapMinutes))),
                () => options.CurrentValue,
                sp.GetRequiredService<IModelProvider>(),
                sp.GetRequiredService<OwnerClock>().Zone,
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<ReplayEvaluationApi>>());
        });
    }

    /// <summary>History search (hybrid when configured) reduced to where and when each hit is.</summary>
    private static ReplayTopicSearch TopicSearch(IServiceProvider sp) => async (topic, since, until, cancellationToken) =>
    {
        var result = await sp.GetRequiredService<HistoryRecallService>()
            .SearchAsync(new HistorySearchRequest { Query = topic, Since = since, Until = until, Limit = 20 }, cancellationToken).ConfigureAwait(false);
        return [.. result.Hits.Select(h => new ReplayTopicHit(h.ChannelId, h.From, h.To))];
    };

    /// <summary>The prompt environment: today's stores and switches, read when a request is built.</summary>
    public static ReplayPromptEnvironment Environment(IServiceProvider sp)
    {
        var clock = sp.GetRequiredService<OwnerClock>();
        return new ReplayPromptEnvironment(
            sp.GetRequiredService<IAgentRuntime>().GetPersonalityAsync,
            sp.GetService<SelfNotesStore>(),
            sp.GetService<SkillRegistry>(),
            sp.GetService<SystemPromptStore>(),
            sp.GetService<HistoryToolsSwitch>(),
            sp.GetRequiredService<IOptionsMonitor<ImageAgingConfig>>(),
            sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>(),
            sp.GetRequiredService<IEventLog>(),
            clock.Zone,
            clock.StampEnabled,
            NotifyNote: () => sp.GetRequiredService<NotifySettingsProvider>().Current.Enabled
                && sp.GetRequiredService<IOptionsMonitor<OutboxOptions>>().CurrentValue.Enabled,
            GroundingNote: () => sp.GetRequiredService<EvidenceCapture>().Enabled,
            MemoryNote: () => sp.GetRequiredService<MemorySettingsStore>().IsMemoryEnabled);
    }

    private static ReplayEvaluationRunner Runner(IServiceProvider sp)
    {
        var options = sp.GetRequiredService<IOptionsMonitor<ReplayOptions>>();
        var direct = sp.GetRequiredService<DirectLlmClient>();
        var models = sp.GetRequiredService<IModelProvider>();
        var tools = sp.GetRequiredService<ToolRegistry>();
        var zone = sp.GetRequiredService<OwnerClock>().Zone;
        return new ReplayEvaluationRunner(
            () => new ReplayRunnerContext(
                options.CurrentValue,
                sp.GetRequiredService<ReplayRunStore>(),
                sp.GetRequiredService<ReplayCorpusReader>(),
                new ReplayKnowledgeBuilder(sp.GetService<IMemoryManagementService>(), sp.GetService<SkillRegistry>()),
                new ReplayRequestBuilder(Environment(sp)),
                sp.GetRequiredService<ILlmClient>(),
                models,
                direct.ProviderFor,
                model => direct.LimitsFor(model) is { } limits ? new ReplayModelLimits(limits.ContextWindow, limits.MaxOutputTokens) : null,
                conversationId => tools.GetDefinitionsForConversation(conversationId),
                WorkingMemory(options.CurrentValue, models, zone, sp.GetRequiredService<ILogger<WorkingMemoryReflector>>()),
                sp.GetRequiredService<IOptionsMonitor<ConversationCompactionConfig>>().CurrentValue,
                sp.GetRequiredService<IOptions<AgentConfig>>().Value.Temperature,
                zone,
                sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<ILogger<ReplayEvaluationRunner>>());
    }

    /// <summary>The working-memory seam: the shipped reflector by default, the prototype for an A/B (<see cref="ReplayOptions.WorkingMemoryImplementation"/>).</summary>
    internal static Func<ILlmClient, IReplayWorkingMemory> WorkingMemory(ReplayOptions options, IModelProvider models, TimeZoneInfo zone, ILogger<WorkingMemoryReflector> logger)
    {
        if (string.Equals(options.EffectiveWorkingMemoryImplementation, ReplayWorkingMemoryImplementations.Prototype, StringComparison.Ordinal))
        {
            return llm => new PrototypeReplayWorkingMemory(llm, options.WorkingMemoryModel ?? models.MemoryModel, zone);
        }

        return llm => new ReplayWorkingMemoryReflectorAdapter(llm, models, options.WorkingMemoryModel, zone, logger);
    }
}
