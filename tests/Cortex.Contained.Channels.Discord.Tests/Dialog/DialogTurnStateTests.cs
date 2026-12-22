using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogTurnStateTests
{
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

    private static DialogTurnState WithTurn(string id = "t1")
    {
        var state = new DialogTurnState();
        state.Begin(id);
        return state;
    }

    [Fact]
    public void AgentOutput_BelongsToTheCurrentTurn()
    {
        var state = WithTurn();

        Assert.Equal("t1", state.OnText());
        Assert.Equal("t1", state.OnSegmentEnd());
        Assert.Equal("t1", state.OnDone());
        Assert.Null(new DialogTurnState().OnText());
    }

    [Fact]
    public void Interrupt_WhileTheAgentStreams_Aborts()
    {
        var state = WithTurn();
        state.OnText();

        Assert.Equal(InterruptAction.Abort, state.Interrupt("t1"));
        Assert.Null(state.CurrentTurnId);
        Assert.Equal(InterruptAction.Stale, state.Interrupt("t1"));
    }

    [Fact]
    public void Interrupt_AfterTheAgentFinished_OnlyRecords()
    {
        var state = WithTurn();
        state.OnDone();

        Assert.Equal(InterruptAction.None, state.Interrupt("t1"));
    }

    [Fact]
    public void Interrupt_DuringAToolRound_DiscardsUntilTheOldGenerationCompletes()
    {
        var state = WithTurn();
        state.OnSegmentEnd();

        Assert.Equal(InterruptAction.Discard, state.Interrupt("t1"));
        state.Begin("t2");
        Assert.Null(state.OnText());
        Assert.Null(state.OnDone());
        Assert.Equal("t2", state.OnText());
        Assert.Equal("t2", state.OnDone());
    }

    [Fact]
    public void Discarding_NeverEndsOnTime_OnlyOnTheOldCompletion()
    {
        var state = WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        state.Begin("t2");

        this.time.Advance(DialogTurnState.DiscardLimit * 2);

        Assert.Null(state.OnText());
        Assert.Null(state.OnDone());
        Assert.Equal("t2", state.OnText());
    }

    [Fact]
    public async Task WaitDiscardEnd_IsDoneWhenNotDiscarding()
    {
        var state = WithTurn();

        await state.WaitDiscardEndAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitDiscardEnd_CompletesOnTheOldCompletion_OrWhenTheSessionEnds()
    {
        var state = WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        var waiting = state.WaitDiscardEndAsync();
        Assert.False(waiting.IsCompleted);

        state.OnDone();
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));

        state.Begin("t2");
        state.OnSegmentEnd();
        state.Interrupt("t2");
        var again = state.WaitDiscardEndAsync();
        Assert.False(again.IsCompleted);
        state.Clear();
        await again.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task EndingTheDiscardAfterAnAbort_ReleasesTheWaiters_AndIgnoresOutputUntilTheNextTurnIsDispatched()
    {
        var state = WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        state.Begin("t2");
        var waiting = state.WaitDiscardEndAsync();

        state.EndAbortedDiscard();

        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Null(state.OnText());
        Assert.Null(state.OnDone());
        state.ResumeOutput();
        Assert.Equal("t2", state.OnText());
        Assert.Equal("t2", state.OnDone());
    }

    [Fact]
    public void AnIgnoredOutputWindow_EndsWithTheNextTurn()
    {
        var state = WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        state.EndAbortedDiscard();

        state.Begin("t2");

        Assert.Equal("t2", state.OnText());
    }

    [Fact]
    public void EndTurn_KeepsDiscarding_Clear_DropsEverything()
    {
        var state = WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        state.Begin("t2");

        Assert.Equal("t2", state.EndTurn());
        state.Begin("t3");
        Assert.Null(state.OnText());

        state.Clear();
        state.Begin("t4");
        Assert.Equal("t4", state.OnText());
    }

    [Fact]
    public void Finish_EndsOnlyTheCurrentTurn()
    {
        var state = WithTurn();

        Assert.False(state.Finish("t0"));
        Assert.True(state.Finish("t1"));
        Assert.Null(state.CurrentTurnId);
    }
}
