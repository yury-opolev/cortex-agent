using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// <see cref="IVoiceEngine"/> backed by the cortex-dialog sidecar (Pipecat). Per voice session it
/// keeps one WebSocket open, streams the owner's microphone into it (keeping the last 30 s for the
/// turns' audio), hands each <c>user_turn</c> to <see cref="DialogUserTurns"/> (wizard, recorder,
/// speaker verification, dispatch; a turn not dispatched is cancelled in the sidecar), relays the
/// agent's streamed reply as <c>agent_text</c>, sends proactive speech as <c>speak</c> and plays the
/// audio it gets back. On <c>interrupted</c> it aborts the generation (unless a tool is executing,
/// whose generation runs on and is discarded, <see cref="DialogTurnState"/>) and records what the
/// user heard; <c>turn_finished</c> ends the turn. A preemptive <c>user_turn</c> is offered to the agent held
/// and released, replaced or discarded by <c>turn_confirmed</c> / <c>turn_resumed</c> (<see cref="DialogPreemption"/>);
/// <c>turn_resumed</c> for a dispatched turn (the user went on before hearing anything) ends it like an
/// interruption. When the sidecar is unreachable it says so through the handler's own TTS, restarts the
/// sidecar and retries with backoff (<see cref="DialogOutage"/>).
/// </summary>
internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
{
    internal const string NoticeEnglish = "I can't hear you right now, give me a moment.";
    internal const string NoticeRussian = "Я тебя сейчас не слышу, дай мне минутку.";
    internal const string SpeakingNoticeEnglish = "Sorry, having trouble speaking right now.";
    internal const string SpeakingNoticeRussian = "Извини, сейчас не получается говорить.";

    private readonly VoiceEngineContext context;
    private readonly ILogger logger;
    private readonly Func<IDialogSocket> socketFactory;
    private readonly VoiceTurnTelemetry telemetry;
    private readonly DialogTurnState turns;
    private readonly TurnAudioBuffer audio = new();
    private readonly DialogUserTurns userTurns;
    private readonly DialogPreemption preemption;
    private readonly ForeignReplies foreign = new();
    private readonly CarriedWords carried = new();
    private readonly DialogSpeechHealth speech;
    private readonly LocalSpeechTurns localSpeech;
    private readonly string conversationId;
    private CancellationTokenSource? sessionCts;
    private Task? runTask;
    private DialogAudioPlayer? player;
    private volatile DialogClient? client;

    public PipecatVoiceEngine(VoiceEngineContext context, Func<IDialogSocket> socketFactory)
    {
        this.context = context;
        this.logger = context.Logger;
        this.socketFactory = socketFactory;
        this.telemetry = new VoiceTurnTelemetry(context.Logger, context.Time);
        this.turns = new DialogTurnState();
        this.userTurns = new DialogUserTurns(context, this.audio);
        this.preemption = new DialogPreemption(context, this.userTurns, this.telemetry);
        this.speech = new DialogSpeechHealth(context);
        this.localSpeech = new LocalSpeechTurns(context);
        this.conversationId = DiscordVoiceHandler.VoiceConversationId(context.Config.TenantId);
    }

    public Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct)
    {
        this.player = new DialogAudioPlayer(sink, this.context.Config.OutputGain);
        this.sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = this.sessionCts.Token;
        this.runTask = Task.Run(() => this.RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopSessionAsync()
    {
        if (this.sessionCts is not { } cts)
        {
            return;
        }

        this.sessionCts = null;
        await cts.CancelAsync().ConfigureAwait(false);
        if (this.runTask is { } run)
        {
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cts.Dispose();
        await this.preemption.DropAsync().ConfigureAwait(false);
        this.telemetry.Complete(interrupted: false);
        this.turns.Clear();
    }

    public async Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct)
    {
        var pump = new MicrophonePump(audioIn, this.SendMicrophone, this.context.Time);
        try
        {
            await pump.RunAsync(ct).ConfigureAwait(false);
            this.LogPumpEnded("end of stream");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Session over.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            this.LogPumpEnded(ex.Message);
        }
    }

    public void OnAgentText(string chunk, string? correlationId = null)
    {
        if (chunk.Length == 0)
        {
            return;
        }

        if (this.turns.IsForeign(correlationId))
        {
            this.foreign.Append(correlationId!, chunk);
        }
        else if (this.turns.OnText(correlationId) is { } turnId && this.client is { } connected)
        {
            this.telemetry.FirstText();
            connected.Post(new AgentTextMessage(turnId, chunk));
        }
    }

    public void OnAgentSegmentEnd(string? correlationId = null)
    {
        if (this.turns.IsForeign(correlationId))
        {
            this.SpeakForeign(correlationId!);
        }
        else
        {
            this.StartToolRound(this.turns.OnSegmentEnd(correlationId));
        }
    }

    public void OnAgentToolStarted(string? correlationId = null)
        => this.StartToolRound(this.turns.OnToolStarted(correlationId));

    public void OnAgentDone(string? correlationId = null, bool aborted = false)
    {
        if (this.turns.IsForeign(correlationId))
        {
            if (aborted)
            {
                this.foreign.Take(correlationId!);
            }
            else
            {
                this.SpeakForeign(correlationId!);
            }
        }
        else if (this.turns.OnDone(correlationId) is { } turnId && this.client is { } connected)
        {
            connected.Post(new AgentDoneMessage(turnId));
        }
    }

    private void StartToolRound(string? turnId)
    {
        if (turnId is not null && this.client is { } connected)
        {
            this.telemetry.ToolRound();
            connected.Post(new AgentToolStartedMessage(turnId));
        }
    }

    private void SpeakForeign(string correlationId)
    {
        if (this.foreign.Take(correlationId) is { } text && !this.TrySpeak(text, language: null))
        {
            this.context.Handler.SpeakLocally(text, null);
        }
    }

    public bool TrySpeak(string text, string? language)
    {
        if (this.client is null)
        {
            return false;
        }

        var message = new SpeakMessage(Guid.NewGuid().ToString("N")[..8], text, language);
        this.localSpeech.Run(
            () =>
            {
                if (this.client is { } connected)
                {
                    connected.Post(message);
                }
                else
                {
                    this.context.Handler.SpeakLocally(text, language);
                }
            },
            this.sessionCts?.Token ?? CancellationToken.None);
        return true;
    }

    public Task OnMessageAsync(DialogMessage message)
    {
        if (message is UserTurnMessage)
        {
            this.context.Handler.OwnerHeard();
        }

        return this.HandleMessageAsync(message);
    }

    private Task HandleMessageAsync(DialogMessage message) => message switch
    {
        UserTurnMessage { Preemptive: true } candidate => this.preemption.OfferAsync(candidate, this.turns.WaitDiscardEndAsync().IsCompleted),
        UserTurnMessage turn => this.OnUserTurnAsync(turn),
        TurnConfirmedMessage confirmed => this.OnConfirmedAsync(confirmed),
        TurnResumedMessage resumed => this.OnResumedAsync(resumed),
        InterruptedMessage interrupted => this.OnInterruptedAsync(interrupted),
        BotStartedSpeakingMessage started => this.OnBotStarted(started),
        TurnFinishedMessage finished => this.OnTurnFinished(finished),
        SpeechFaultMessage fault => OnSpeech(() => this.speech.OnFault(fault)),
        SpeechOkMessage ok => OnSpeech(() => this.speech.OnOk(ok)),
        _ => Task.CompletedTask,
    };

    private static Task OnSpeech(Action handle)
    {
        handle();
        return Task.CompletedTask;
    }

    public async Task OnAudioAsync(ReadOnlyMemory<byte> pcm)
    {
        if (this.player is { } output && this.sessionCts is { } cts)
        {
            await this.localSpeech.WaitAsync(cts.Token).ConfigureAwait(false);
            this.telemetry.FirstAudio();
            await output.PlayAsync(pcm, cts.Token).ConfigureAwait(false);
        }
    }

    private void SendMicrophone(ReadOnlyMemory<byte> pcm)
    {
        if (this.client is { } connected)
        {
            connected.PostAudio(pcm);
            this.audio.Append(pcm.Span);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var outage = new DialogOutage();
        while (!ct.IsCancellationRequested)
        {
            var stable = await this.RunConnectionAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var step = outage.Next(stable);
            if (step.GiveUp)
            {
                this.LogGaveUp(DialogOutage.Delays.Length);
                return;
            }

            if (!await this.RecoverAsync(step, ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>The notice, a sidecar restart and the backoff of one outage step; false once the session ended.</summary>
    private async Task<bool> RecoverAsync(OutageStep step, CancellationToken ct)
    {
        if (step.SpeakNotice)
        {
            var russian = string.Equals(this.context.Handler.Language(), "ru", StringComparison.OrdinalIgnoreCase);
            this.context.Handler.SpeakLocally(russian ? NoticeRussian : NoticeEnglish, russian ? "ru" : "en");
        }

        try
        {
            if (step.Restart && this.context.Config.DialogRecovery is { } recovery)
            {
                this.LogRestarting();
                await recovery.RestartAsync(ct).ConfigureAwait(false);
            }

            await Task.Delay(step.Delay, this.context.Time, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>One connection, from connect to close; true when it stayed up for <see cref="DialogOutage.StableAfter"/>.</summary>
    private async Task<bool> RunConnectionAsync(CancellationToken ct)
    {
        DateTimeOffset? connectedAt = null;
        try
        {
            var socket = this.socketFactory();
            await using (socket.ConfigureAwait(false))
            {
                await socket.ConnectAsync(this.context.Config.DialogUri, ct).ConfigureAwait(false);
                if (await this.AuthenticateAsync(socket, ct).ConfigureAwait(false))
                {
                    connectedAt = this.context.Time.GetUtcNow();
                    var connected = new DialogClient(socket);
                    this.audio.Reset();
                    connected.Post(new SessionStartMessage(this.conversationId, this.context.Handler.Language())
                    {
                        Voices = this.context.Handler.Voices(),
                    });
                    this.client = connected;
                    this.LogConnected(this.context.Config.DialogUri);
                    await connected.RunAsync(this, ct).ConfigureAwait(false);
                    this.LogDisconnected();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Session over.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.LogConnectionFailed(this.context.Config.DialogUri, ex.GetType().Name);
        }
        finally
        {
            this.client = null;
        }

        if (!ct.IsCancellationRequested && this.turns.CurrentTurnId is { } lost)
        {
            await this.EndTurnAsync(lost, playedText: null).ConfigureAwait(false);
        }

        await this.preemption.DropAsync().ConfigureAwait(false);

        return connectedAt is { } at && this.context.Time.GetUtcNow() - at >= DialogOutage.StableAfter;
    }

    /// <summary>Nothing is sent and nothing from the peer is acted on until it proved the shared key (<see cref="DialogHandshake"/>).</summary>
    private async Task<bool> AuthenticateAsync(IDialogSocket socket, CancellationToken ct)
    {
        var config = this.context.Config;
        var failure = await DialogHandshake.AuthenticateAsync(socket, config.DialogKey?.Invoke(), this.context.Time, ct).ConfigureAwait(false);
        if (failure is null)
        {
            return true;
        }

        this.LogAuthenticationFailed(config.DialogUri, failure);
        return false;
    }

    private Task OnUserTurnAsync(UserTurnMessage turn)
    {
        this.telemetry.Begin(turn);
        return this.StartTurnAsync(new DecidedTurn(turn, this.userTurns.Cut(turn)));
    }

    private async Task OnConfirmedAsync(TurnConfirmedMessage confirmed)
    {
        if (await this.preemption.ConfirmAsync(confirmed).ConfigureAwait(false) is { } decided)
        {
            await this.StartTurnAsync(decided).ConfigureAwait(false);
        }
    }

    /// <summary>The user went on: a waiting candidate is withdrawn; a dispatched turn (nothing of it heard yet) ends like an interruption.</summary>
    private async Task OnResumedAsync(TurnResumedMessage resumed)
    {
        if (!await this.preemption.ResumeAsync(resumed.TurnId).ConfigureAwait(false))
        {
            await this.EndTurnAsync(resumed.TurnId, playedText: string.Empty).ConfigureAwait(false);
        }
    }

    private async Task StartTurnAsync(DecidedTurn next)
    {
        var decided = this.carried.Merge(next);
        var turn = decided.Turn;
        this.turns.Begin(turn.TurnId, this.userTurns.CorrelationOf(turn.TurnId));
        var discarded = this.turns.WaitDiscardEndAsync();
        if (!discarded.IsCompleted && this.sessionCts is { } cts)
        {
            this.carried.Wait(decided);

            // Off the receive loop: it must keep handling the sidecar's messages and audio meanwhile.
            _ = this.HandleAfterDiscardAsync(decided, discarded, cts.Token);
            return;
        }

        await this.HandleUserTurnAsync(decided).ConfigureAwait(false);
    }

    /// <summary>Holds a turn back until the generation the user interrupted during a tool round is over, so the agent runs it as its own turn.</summary>
    private async Task HandleAfterDiscardAsync(DecidedTurn decided, Task discarded, CancellationToken ct)
    {
        var turn = decided.Turn;
        try
        {
            try
            {
                await discarded.WaitAsync(DialogTurnState.DiscardLimit, this.context.Time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                this.LogDiscardLimit(turn.TurnId);
                await VoiceAgentActions.AbortGenerationAsync(
                    this.logger, this.conversationId, this.context.Agent.OnAbortGeneration, "pipecat-discard-limit").ConfigureAwait(false);
                this.turns.EndAbortedDiscard();
            }

            if (this.carried.TryTake(turn.TurnId) || this.turns.CurrentTurnId == turn.TurnId)
            {
                await this.HandleUserTurnAsync(decided).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Session over.
        }
    }

    private async Task HandleUserTurnAsync(DecidedTurn decided)
    {
        var turn = decided.Turn;
        var outcome = await this.userTurns.HandleAsync(
            turn, decided.Pcm, new TurnDispatch(this.turns.ResumeOutput, decided.Held, decided.Gate)).ConfigureAwait(false);
        await this.preemption.SettleAsync(decided, outcome).ConfigureAwait(false);
        if (outcome == UserTurnOutcome.Dispatched)
        {
            this.telemetry.Dispatched();
            if (this.sessionCts is { } cts)
            {
                _ = this.ExpireTurnAsync(turn.TurnId, cts.Token);
            }

            return;
        }

        this.telemetry.Outcome(outcome);
        if (this.turns.Finish(turn.TurnId))
        {
            this.client?.Post(new CancelMessage(turn.TurnId));
            this.telemetry.Complete(interrupted: false);
        }
    }

    /// <summary>A dispatched turn whose completion never comes is finished, so the sidecar does not stay in it.</summary>
    private async Task ExpireTurnAsync(string turnId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(DialogTurnState.TurnLimit, this.context.Time, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (this.turns.Expire(turnId))
        {
            this.LogTurnExpired(turnId);
            this.client?.Post(new AgentDoneMessage(turnId));
        }
    }

    private Task OnInterruptedAsync(InterruptedMessage interrupted)
    {
        this.carried.SpokenOver(interrupted.TurnId);
        return this.EndTurnAsync(interrupted.TurnId, interrupted.PlayedText, interrupted.Cue, interrupted.FalseInterrupts);
    }

    /// <summary>
    /// The user took the floor (or the sidecar went away) during the turn: abort or discard the generation, keep what
    /// was heard. <paramref name="playedText"/> is null when what was heard is unknown (a lost connection).
    /// </summary>
    private async Task EndTurnAsync(string turnId, string? playedText, bool cue = false, int falseInterrupts = 0)
    {
        var action = this.turns.Interrupt(turnId, out var unheardReply);
        if (action == InterruptAction.Stale)
        {
            return;
        }

        this.player?.Clear();
        this.telemetry.Complete(interrupted: true, cue, falseInterrupts);
        if (action == InterruptAction.Abort)
        {
            await VoiceAgentActions.AbortGenerationAsync(
                this.logger, this.conversationId, this.context.Agent.OnAbortGeneration, "pipecat-interrupted").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(playedText))
        {
            var progress = new PlaybackProgress([playedText], null, 0.0);
            await VoiceAgentActions.CommitInterruptAsync(
                this.logger, this.conversationId, this.context.Agent.OnTurnInterrupted, progress).ConfigureAwait(false);
        }
        else if (playedText is not null && (unheardReply || this.speech.Lost(turnId)))
        {
            await VoiceAgentActions.CommitUnheardAsync(
                this.logger, this.conversationId, this.context.Agent.OnTurnInterrupted).ConfigureAwait(false);
        }
    }

    private Task OnBotStarted(BotStartedSpeakingMessage started)
    {
        this.turns.OnAudible(started.TurnId);
        return Task.CompletedTask;
    }

    private Task OnTurnFinished(TurnFinishedMessage finished)
    {
        if (!this.turns.Finish(finished.TurnId))
        {
            return Task.CompletedTask;
        }

        this.telemetry.Complete(interrupted: false, finished.Cue, finished.FalseInterrupts);

        // The reply is in the agent's history as if all of it had been heard.
        return finished.SpeechLost
            ? VoiceAgentActions.CommitSpeechLostAsync(
                this.logger, this.conversationId, this.context.Agent.OnTurnInterrupted, finished.PlayedText)
            : Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: connected to {DialogUri}")]
    private partial void LogConnected(Uri dialogUri);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: cortex-dialog at {DialogUri} failed authentication ({Reason}); nothing was sent to it")]
    private partial void LogAuthenticationFailed(Uri dialogUri, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection closed by cortex-dialog; reconnecting")]
    private partial void LogDisconnected();

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection to {DialogUri} failed ({ErrorType}); retrying")]
    private partial void LogConnectionFailed(Uri dialogUri, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: cortex-dialog unreachable; restarting the sidecar")]
    private partial void LogRestarting();

    [LoggerMessage(Level = LogLevel.Error, Message = "voice-dialog: cortex-dialog still unreachable after {Attempts} attempts; giving up until the owner joins voice again")]
    private partial void LogGaveUp(int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: the interrupted generation did not complete in time; aborting it and dispatching turn {TurnId}")]
    private partial void LogDiscardLimit(string turnId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: turn {TurnId} never completed; finishing it")]
    private partial void LogTurnExpired(string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: microphone stream ended: {Error}")]
    private partial void LogPumpEnded(string error);
}
