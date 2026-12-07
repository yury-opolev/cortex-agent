using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayWorkingMemoryReflectorAdapterTests
{
    private static readonly ReplayWorkingMemoryProfile Profile = new(7, false, 12, 20_000);
    private static readonly DateTimeOffset Now = T0.AddMinutes(10);
    private static readonly ReplayWorkingMemoryThread Gym = new("wm_gym", "Gym session", "Day B, leg press done", ["discord-voice"], T0, T0, ["msg:1"]) { OwnerRefs = ["msg:1"] };
    private static readonly ReplayWorkingMemoryThread Deploy = new("wm_dep", "Azure deploy", "v0.2.367 healthy", ["discord-dm"], T0, T0, ["msg:9"]) { OwnerRefs = ["msg:9"] };
    private static readonly ReplayWorkingMemoryState Previous = new(3, T0, [Gym, Deploy]);

    private static readonly IReadOnlyList<ReplayExchange> Exchanges =
    [
        new("discord-voice-default", "discord-voice", Now, Owner(2, "discord-voice-default", Now.AddSeconds(-4), "captain's chair done"), [Emma(3, "discord-voice-default", Now, "nice, 90 s rest")]),
    ];

    private readonly ScriptedLlm llm = new();
    private readonly IModelProvider models = Substitute.For<IModelProvider>();

    public ReplayWorkingMemoryReflectorAdapterTests()
    {
        this.models.MemoryModel.Returns("memory-model");
    }

    private ReplayWorkingMemoryReflectorAdapter Adapter() =>
        new(this.llm, this.models, null, TimeZoneInfo.Utc, NullLogger<WorkingMemoryReflector>.Instance, _ => "wm_new00001");

    private void Answer(params string[] answers)
    {
        var queue = new Queue<string>(answers);
        this.llm.Complete = _ => new LlmCompletionResult { Success = true, Content = queue.Dequeue(), Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 5 } };
    }

    [Fact]
    public async Task ApplyAsync_OneRealReflectorCall_WithTheShippedPromptAndExchangeLines()
    {
        this.Answer("""{"ops":[{"op":"update","id":"wm_gym","state":"resting 90 s","refs":["msg:2","msg:3"]}]}""");

        var next = await this.Adapter().ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None);

        var request = Assert.Single(this.llm.Requests);
        Assert.Equal("memory-model", request.Model);
        Assert.Equal(WorkingMemoryPrompts.SystemPrompt, request.Messages[0].Content);
        Assert.Contains("[msg:2 owner discord-voice 10:09] captain's chair done", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("[msg:3 assistant discord-voice 10:10] nice, 90 s rest", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Equal(4, next.Version);
        Assert.Equal<DateTimeOffset?>(Now, next.UpdatedAt);
        Assert.Null(next.LastFailure);
        var gym = next.Threads.Single(t => t.Id == "wm_gym");
        Assert.Equal(("resting 90 s", "msg:2", Now.AddSeconds(-4)), (gym.State, gym.Refs[0], gym.TouchedAt));
        Assert.Equal(["msg:2", "msg:1"], gym.OwnerRefs);
        var deploy = next.Threads.Single(t => t.Id == "wm_dep");
        Assert.Equal(("Azure deploy", "v0.2.367 healthy", T0), (deploy.Title, deploy.State, deploy.TouchedAt));
    }

    [Fact]
    public async Task ApplyAsync_OnlyOwnerMessagesCreateThreads_AnAddCitingEmmaAloneIsDropped()
    {
        this.Answer("""{"ops":[{"op":"add","title":"Rest timer","state":"90 s","refs":["msg:3"]},{"op":"add","title":"Chair","state":"done","refs":["msg:2"]}]}""");

        var next = await this.Adapter().ApplyAsync(ReplayWorkingMemoryState.Empty, Exchanges, Now, Profile, CancellationToken.None);

        var thread = Assert.Single(next.Threads);
        Assert.Equal(("Chair", "wm_new00001"), (thread.Title, thread.Id));
        Assert.Equal(["msg:2"], thread.OwnerRefs);
    }

    [Fact]
    public async Task ApplyAsync_TheEventLinesAndUnverifiedProactiveRows_ReachTheReflectorLikeLive()
    {
        var events = new[]
        {
            new EventRecord(1, "ev_tool1", Now.AddSeconds(-3), EventTypes.ToolResult, "emma", null, "discord-voice", null, null, null, null, new JsonObject { ["tool"] = "timer_start", ["ok"] = true }),
            new EventRecord(2, "ev_del1", Now.AddSeconds(-1), EventTypes.DeliveryAttempted, "emma", "run1", "discord-voice", null, null, null, null, []),
        };
        ReplayExchange[] exchanges =
        [
            Exchanges[0] with { Events = events },
            new("discord-dm", "discord-dm", Now.AddMinutes(1), null, [Emma(7, "discord-dm", Now.AddMinutes(1), "pushed a note", category: MessageCategory.Proactive)]) { UnverifiedIds = [7] },
        ];
        this.Answer("""{"ops":[]}""");

        await this.Adapter().ApplyAsync(Previous, exchanges, Now.AddMinutes(1), Profile, CancellationToken.None);

        var input = this.llm.Requests.Single().Messages[1].Content!;
        Assert.Contains("[ev_tool1 tool discord-voice", input, StringComparison.Ordinal);
        Assert.Contains("timer_start ok", input, StringComparison.Ordinal);
        Assert.Contains("[ev_del1 delivery discord-voice", input, StringComparison.Ordinal);
        Assert.Contains("[msg:7 external discord-dm", input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyAsync_InvalidAnswer_KeepsThePreviousVersionWithAReason()
    {
        this.Answer("sure!");

        var next = await this.Adapter().ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None);

        Assert.Equal((3, "invalid_output"), (next.Version, next.LastFailure));
        Assert.Equal(Previous.Threads, next.Threads);
    }

    [Fact]
    public async Task ApplyAsync_ProviderRejectsTheRequest_KeepsThePreviousWithTheStatusLabel()
    {
        this.llm.Complete = _ => new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 400 prompt is too long: body" };

        var next = await this.Adapter().ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None);

        Assert.Equal(("llm_error", "HTTP 400"), (next.LastFailure, next.FailureStatus));
    }

    [Fact]
    public async Task ApplyAsync_NoExchanges_MakesNoCall()
    {
        var next = await this.Adapter().ApplyAsync(Previous, [], Now, Profile, CancellationToken.None);

        Assert.Same(Previous, next);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task ApplyAsync_BudgetStop_IsRethrown_NotKeptAsAFailedUpdate()
    {
        this.llm.Complete = _ => throw new ReplayBudgetExceededException("The replay budget is reached.");

        await Assert.ThrowsAsync<ReplayBudgetExceededException>(() => this.Adapter().ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None));
    }

    [Fact]
    public async Task ApplyAsync_OverTheTimelineBatches_MatchesTheRealReplayHelper()
    {
        IReadOnlyList<ReplayExchange> exchanges =
        [
            new("discord-dm", "discord-dm", T0.AddSeconds(5), Owner(2, "discord-dm", T0, "gym today: day B"), [Emma(3, "discord-dm", T0.AddSeconds(5), "have fun")]),
            new("discord-voice-default", "discord-voice", T0.AddMinutes(30).AddSeconds(5), Owner(4, "discord-voice-default", T0.AddMinutes(30), "leg press done"), [Emma(5, "discord-voice-default", T0.AddMinutes(30).AddSeconds(5), "nice")]),
        ];
        string[] answers =
        [
            """{"ops":[{"op":"add","title":"Gym session","state":"Day B planned","refs":["msg:2"]}]}""",
            """{"ops":[{"op":"update","id":"wm_new00001","state":"Day B, leg press done","refs":["msg:4"]}]}""",
        ];
        var batches = ReplayWorkingMemoryTimeline.Batches(exchanges, TimeSpan.FromSeconds(5));

        this.Answer(answers);
        var state = ReplayWorkingMemoryState.Empty;
        foreach (var batch in batches)
        {
            state = await this.Adapter().ApplyAsync(state, batch.Exchanges, batch.FinishedAt, Profile, CancellationToken.None);
        }

        this.Answer(answers);
        var reflector = new WorkingMemoryReflector(
            this.llm, this.models, () => ReplayWorkingMemoryReflectorAdapter.Options(Profile, null), TimeZoneInfo.Utc, NullLogger<WorkingMemoryReflector>.Instance, _ => "wm_new00001");
        var real = await WorkingMemoryReplay.BuildAsync(
            reflector,
            [.. batches.Select(b => new WorkingMemoryReplayTurn(b.FinishedAt, ReplayWorkingMemoryReflectorAdapter.ToExchanges(b.Exchanges)))],
            null,
            CancellationToken.None);

        Assert.Equal(2, batches.Count);
        Assert.Equal(
            real.Threads.Select(t => (t.Id, t.Title, t.State, string.Join(',', t.Refs), string.Join(',', t.OwnerRefs), string.Join(',', t.Channels), t.StartedAt, t.TouchedAt)),
            state.Threads.Select(t => (t.Id, t.Title, t.State, string.Join(',', t.Refs), string.Join(',', t.OwnerRefs), string.Join(',', t.Channels), t.StartedAt, t.TouchedAt)));
        Assert.Equal("Day B, leg press done", Assert.Single(state.Threads).State);
    }

    [Fact]
    public void Registration_RealByDefault_PrototypeSelectable_UnknownRejected()
    {
        var real = ReplayRegistration.WorkingMemory(new ReplayOptions(), this.models, TimeZoneInfo.Utc, NullLogger<WorkingMemoryReflector>.Instance)(this.llm);
        var prototype = ReplayRegistration.WorkingMemory(
            new ReplayOptions { WorkingMemoryImplementation = ReplayWorkingMemoryImplementations.Prototype }, this.models, TimeZoneInfo.Utc, NullLogger<WorkingMemoryReflector>.Instance)(this.llm);

        Assert.IsType<ReplayWorkingMemoryReflectorAdapter>(real);
        Assert.IsType<PrototypeReplayWorkingMemory>(prototype);
        Assert.NotNull(new ReplayOptions { WorkingMemoryImplementation = "other" }.Validate());
    }

    [Theory]
    [InlineData("Real", "real")]
    [InlineData("PROTOTYPE", "prototype")]
    public void Implementation_IsCaseInsensitive(string configured, string expected)
    {
        var options = new ReplayOptions { WorkingMemoryImplementation = configured };

        Assert.Null(options.Validate());
        Assert.Equal(expected, options.EffectiveWorkingMemoryImplementation);
        Assert.IsType(
            expected == "real" ? typeof(ReplayWorkingMemoryReflectorAdapter) : typeof(PrototypeReplayWorkingMemory),
            ReplayRegistration.WorkingMemory(options, this.models, TimeZoneInfo.Utc, NullLogger<WorkingMemoryReflector>.Instance)(this.llm));
    }

    [Fact]
    public void AddReplayOptions_InvalidConfiguration_IsReadableWithoutThrowing_AndFailsItsOwnValidation()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Evaluation:Replay:WorkingMemoryImplementation"] = "Real",
                ["Evaluation:Replay:PrivateChannels:0"] = "discord-guild",
                ["Evaluation:Replay:Models:0"] = "m",
                ["Evaluation:Replay:Models:1"] = "m",
                ["Evaluation:Replay:S2MaxThreads"] = "1",
            })
            .Build();
        var services = new ServiceCollection();
        ReplayRegistration.AddReplayOptions(services, configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<ReplayOptions>>().CurrentValue;

        Assert.NotNull(options.Validate());
    }
}
