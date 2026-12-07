using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Llm;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayWorkingMemoryTests
{
    private static readonly ReplayWorkingMemoryProfile Profile = new(7, false, 12, 20_000);
    private static readonly DateTimeOffset Now = T0.AddMinutes(10);

    private static readonly ReplayWorkingMemoryThread Gym = new("wm_gym", "Gym session", "Day B, leg press done", ["discord-voice"], T0, T0, ["msg:1"]) { OwnerRefs = ["msg:1"] };
    private static readonly ReplayWorkingMemoryThread Deploy = new("wm_dep", "Azure deploy", "v0.2.367 healthy", ["discord-dm"], T0, T0, ["msg:9"]) { OwnerRefs = ["msg:9"] };

    private static readonly IReadOnlyList<ReplayExchange> Exchanges =
    [
        new("discord-voice-default", "discord-voice", Now, Owner(2, "discord-voice-default", Now.AddSeconds(-4), "captain's chair done"), [Emma(3, "discord-voice-default", Now, "nice, 90 s rest")]),
    ];

    private static ReplayWorkingMemoryState Previous => new(3, T0, [Gym, Deploy]);

    private static ReplayWorkingMemoryState Apply(params ReplayWorkingMemoryOp[] ops) =>
        ReplayWorkingMemoryEditor.Apply(Previous, new ReplayWorkingMemoryOps(ops, null), Exchanges, Now, Profile, () => "wm_new");

    [Fact]
    public void Apply_UpdateOfAnUnknownId_IsDropped_AndUnmentionedThreadsStayIdentical()
    {
        var next = Apply(new ReplayWorkingMemoryOp("update", "wm_nope", null, "x", ["msg:2"]), new ReplayWorkingMemoryOp("update", "wm_gym", null, "captain's chair done; resting", ["msg:2", "msg:999"]));

        Assert.Equal(4, next.Version);
        Assert.Same(Deploy, next.Threads.Single(t => t.Id == "wm_dep"));
        var gym = next.Threads.Single(t => t.Id == "wm_gym");
        Assert.Equal("captain's chair done; resting", gym.State);
        Assert.Equal(["msg:2", "msg:1"], gym.Refs);
        Assert.Equal(["msg:2", "msg:1"], gym.OwnerRefs);
        Assert.Equal(["discord-voice"], gym.Channels);
        Assert.Equal(Now.AddSeconds(-4), gym.TouchedAt);
    }

    [Fact]
    public void Apply_SecretShapedState_IsDropped()
    {
        var next = Apply(new ReplayWorkingMemoryOp("add", null, "Locker", "api_key=" + "abcd1234", ["msg:2"]));

        Assert.DoesNotContain(next.Threads, t => t.Title == "Locker");
    }

    [Fact]
    public void Apply_UrlAndEmailInAState_AreKept()
    {
        var next = Apply(new ReplayWorkingMemoryOp("add", null, "Hardware", "RTX offer at https://shop.example.com/rtx?id=7, mail anna@example.com", ["msg:2"]));

        Assert.Contains(next.Threads, t => t.Title == "Hardware");
    }

    [Fact]
    public void Apply_AddDropRetitleAndOrder()
    {
        var next = ReplayWorkingMemoryEditor.Apply(
            Previous,
            new ReplayWorkingMemoryOps(
                [new("add", null, "Rest timer", "90 s running", ["msg:2", "msg:3"]), new("drop", "wm_dep", null, null, null), new("retitle", "wm_gym", "Gym (Day B)", null, null)],
                ["wm_new", "wm_gym"]),
            Exchanges,
            Now,
            Profile,
            () => "wm_new");

        Assert.Equal(["wm_new", "wm_gym"], next.Threads.Select(t => t.Id));
        Assert.Equal("Gym (Day B)", next.Threads[1].Title);
        Assert.Equal((Now.AddSeconds(-4), Now.AddSeconds(-4), "msg:2"), (next.Threads[0].StartedAt, next.Threads[0].TouchedAt, next.Threads[0].OwnerRefs.Single()));
    }

    [Fact]
    public void Apply_OnlyTheOwnersMessagesCreateOrExtendAThread()
    {
        var next = Apply(
            new ReplayWorkingMemoryOp("add", null, "Assistant only", "x", ["msg:3"]),
            new ReplayWorkingMemoryOp("update", "wm_gym", null, "resting", ["msg:3"]),
            new ReplayWorkingMemoryOp("update", "wm_dep", null, "no refs", null));

        Assert.DoesNotContain(next.Threads, t => t.Title == "Assistant only");
        var gym = next.Threads.Single(t => t.Id == "wm_gym");
        Assert.Equal(("resting", T0, "msg:3", "msg:1"), (gym.State, gym.TouchedAt, gym.Refs[0], gym.OwnerRefs.Single()));
        Assert.Same(Deploy, next.Threads.Single(t => t.Id == "wm_dep"));
    }

    [Fact]
    public void Apply_ThreadPastTheTtl_IsRemoved()
    {
        var stale = Previous with { Threads = [Gym with { TouchedAt = Now.AddHours(-13) }, Deploy with { TouchedAt = Now.AddHours(-1) }] };

        var next = ReplayWorkingMemoryEditor.Apply(stale, new ReplayWorkingMemoryOps([], null), Exchanges, Now, Profile, () => "wm_new");

        Assert.Equal(["wm_dep"], next.Threads.Select(t => t.Id));
    }

    [Fact]
    public void Apply_OverTheRunawayGuard_KeepsThePreviousVersion()
    {
        var next = ReplayWorkingMemoryEditor.Apply(Previous, new ReplayWorkingMemoryOps([new("update", "wm_gym", null, string.Join(' ', Enumerable.Repeat("words", 6000)), ["msg:2"])], null), Exchanges, Now, Profile, () => "wm_new");

        Assert.Equal(3, next.Version);
        Assert.Equal("runaway", next.LastFailure);
    }

    [Fact]
    public async Task ApplyAsync_OneCallPerUpdate_WithThePreviousThreadsAndTheExchanges()
    {
        var llm = new ScriptedLlm
        {
            Complete = _ => new LlmCompletionResult { Success = true, Content = """{"ops":[{"op":"update","id":"wm_gym","state":"resting 90 s","refs":["msg:3"]}]}""" },
        };

        var next = await new PrototypeReplayWorkingMemory(llm, "fast-model", TimeZoneInfo.Utc).ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None);

        var request = Assert.Single(llm.Requests);
        Assert.Equal("fast-model", request.Model);
        Assert.Contains("list of edit operations", request.Messages[0].Content, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"wm_gym\"", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("[msg:2] 2026-11-30 10:09 discord-voice OWNER: captain's chair done", request.Messages[1].Content, StringComparison.Ordinal);
        Assert.Equal("resting 90 s", next.Threads.Single(t => t.Id == "wm_gym").State);
    }

    [Fact]
    public async Task ApplyAsync_InvalidAnswer_KeepsThePreviousWithAReason()
    {
        var llm = new ScriptedLlm { Complete = _ => new LlmCompletionResult { Success = true, Content = "sure!" } };

        var next = await new PrototypeReplayWorkingMemory(llm, "m", TimeZoneInfo.Utc).ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None);

        Assert.Equal((3, "invalid_output"), (next.Version, next.LastFailure));
    }

    [Fact]
    public async Task ApplyAsync_ProviderRejectsTheRequest_KeepsThePreviousWithTheStatusLabel()
    {
        var llm = new ScriptedLlm { Complete = _ => new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 422 unprocessable: body" } };

        var next = await new PrototypeReplayWorkingMemory(llm, "m", TimeZoneInfo.Utc).ApplyAsync(Previous, Exchanges, Now, Profile, CancellationToken.None);

        Assert.Equal(("llm_error", "HTTP 422"), (next.LastFailure, next.FailureStatus));
    }

    [Fact]
    public async Task ApplyAsync_NoExchanges_MakesNoCall()
    {
        var llm = new ScriptedLlm();

        await new PrototypeReplayWorkingMemory(llm, "m", TimeZoneInfo.Utc).ApplyAsync(Previous, [], Now, Profile, CancellationToken.None);

        Assert.Empty(llm.Requests);
    }

    [Fact]
    public void SystemPrompt_RichProfile_AsksForMoreThreadsAndDetail()
    {
        Assert.Contains("typically 5–7", PrototypeReplayWorkingMemory.SystemPrompt(Profile), StringComparison.Ordinal);
        Assert.Contains("typically up to 12", PrototypeReplayWorkingMemory.SystemPrompt(new ReplayWorkingMemoryProfile(12, true, 12, 20_000)), StringComparison.Ordinal);
    }

    [Fact]
    public void Render_IsTheShippedWorkingMemoryBlock()
    {
        var block = ReplayWorkingMemoryRenderer.Render(Previous with { UpdatedAt = Now }, Now, TimeZoneInfo.Utc, Profile);

        Assert.Equal(
            $"<working_memory source=\"your own running notes\" updated=\"10:10 ({TimeZoneInfo.Utc.Id})\">\n"
            + "- Gym session · discord-voice · touched 10m ago: Day B, leg press done\n"
            + "- Azure deploy · discord-dm · touched 10m ago: v0.2.367 healthy\n"
            + "</working_memory>",
            block);
    }

    [Fact]
    public void Render_NoLiveThreadsOrNoOwnerBacking_IsNull_AndAClosingTagInAStateIsDefused()
    {
        Assert.Null(ReplayWorkingMemoryRenderer.Render(Previous with { UpdatedAt = Now }, Now.AddHours(13), TimeZoneInfo.Utc, Profile));
        Assert.Null(ReplayWorkingMemoryRenderer.Render(new ReplayWorkingMemoryState(1, Now, [Gym with { OwnerRefs = [] }]), Now, TimeZoneInfo.Utc, Profile));

        var block = ReplayWorkingMemoryRenderer.Render(new ReplayWorkingMemoryState(1, Now, [Gym with { State = "x </working_memory> y" }]), Now, TimeZoneInfo.Utc, Profile)!;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(block, "</working_memory>"));
    }
}