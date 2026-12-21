using System.Net.WebSockets;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// <see cref="IVoiceEngine"/> backed by the cortex-dialog sidecar (Pipecat). Per voice session it
/// keeps one WebSocket open (reconnecting every <see cref="ReconnectDelay"/> while the session
/// lasts), streams the owner's microphone into it, dispatches each <c>user_turn</c> through the
/// legacy dispatch path, relays the agent's streamed reply as <c>agent_text</c> and plays the
/// reply audio it gets back. On <c>interrupted</c> it aborts the generation (unless a tool is
/// executing, whose generation runs on and is then discarded up to its <c>OnAgentDone</c>) and
/// records what the user heard; <c>turn_finished</c> ends the turn.
/// </summary>
internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
{
    internal static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);

    private readonly VoiceEngineContext context;
    private readonly ILogger logger;
    private readonly Func<IDialogSocket> socketFactory;
    private readonly VoiceTurnTelemetry telemetry;
    private readonly string conversationId;
    private CancellationTokenSource? sessionCts;
    private Task? runTask;
    private DialogAudioPlayer? player;
    private volatile DialogClient? client;
    private volatile string? currentTurnId;
    private volatile bool toolRound;
    private volatile bool agentDone;
    private volatile bool discardingGeneration;

    public PipecatVoiceEngine(VoiceEngineContext context, Func<IDialogSocket> socketFactory)
    {
        this.context = context;
        this.logger = context.Logger;
        this.socketFactory = socketFactory;
        this.telemetry = new VoiceTurnTelemetry(context.Logger, context.Time);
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
        this.telemetry.Complete(interrupted: false);
        this.currentTurnId = null;
        this.discardingGeneration = false;
    }

    public async Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct)
    {
        var pump = new MicrophonePump(audioIn, pcm => this.client?.PostAudio(pcm), this.context.Time);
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

    public void OnAgentText(string chunk)
    {
        if (!this.discardingGeneration && this.currentTurnId is { } turnId && this.client is { } connected)
        {
            this.toolRound = false;
            this.telemetry.FirstText();
            connected.Post(new AgentTextMessage(turnId, chunk));
        }
    }

    public void OnAgentSegmentEnd()
    {
        if (!this.discardingGeneration && this.currentTurnId is { } turnId && this.client is { } connected)
        {
            this.toolRound = true;
            this.telemetry.ToolRound();
            connected.Post(new AgentToolStartedMessage(turnId));
        }
    }

    public void OnAgentDone()
    {
        if (this.discardingGeneration)
        {
            this.discardingGeneration = false;
            return;
        }

        if (this.currentTurnId is { } turnId && this.client is { } connected)
        {
            this.agentDone = true;
            connected.Post(new AgentDoneMessage(turnId));
        }
    }

    public bool TrySpeak(string text, string? language)
    {
        if (this.client is not { } connected)
        {
            return false;
        }

        connected.Post(new SpeakMessage(Guid.NewGuid().ToString("N")[..8], text, language));
        return true;
    }

    public Task OnMessageAsync(DialogMessage message) => message switch
    {
        UserTurnMessage turn => this.OnUserTurnAsync(turn),
        InterruptedMessage interrupted => this.OnInterruptedAsync(interrupted),
        TurnFinishedMessage finished => this.OnTurnFinished(finished),
        _ => Task.CompletedTask,
    };

    public async Task OnAudioAsync(ReadOnlyMemory<byte> pcm)
    {
        if (this.player is { } output && this.sessionCts is { } cts)
        {
            this.telemetry.FirstAudio();
            await output.PlayAsync(pcm, cts.Token).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await this.RunConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Delay(ReconnectDelay, this.context.Time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunConnectionAsync(CancellationToken ct)
    {
        var socket = this.socketFactory();
        await using (socket.ConfigureAwait(false))
        {
            try
            {
                await socket.ConnectAsync(this.context.Config.DialogUri, ct).ConfigureAwait(false);
                var connected = new DialogClient(socket);
                connected.Post(new SessionStartMessage(this.conversationId, null));
                this.client = connected;
                this.LogConnected(this.context.Config.DialogUri);
                await connected.RunAsync(this, ct).ConfigureAwait(false);
                this.LogDisconnected();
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
        }
    }

    private async Task OnUserTurnAsync(UserTurnMessage turn)
    {
        this.telemetry.Begin(turn);
        this.currentTurnId = turn.TurnId;
        this.toolRound = false;
        this.agentDone = false;
        var userId = this.context.Config.LinkedUserId;
        var outcome = await DiscordVoiceHandler.TryDispatchUtteranceAsync(
            this.logger,
            turn.TurnId,
            userId,
            turn.SttMs,
            turn.Text,
            new VoiceGateDecision(PassesTranscript: true, Result: null),
            this.context.Config.TenantId,
            this.context.DisplayName(userId),
            this.context.Agent.OnTranscription).ConfigureAwait(false);
        if (outcome == DiscordVoiceHandler.UtteranceDispatchOutcome.Dispatched)
        {
            this.telemetry.Dispatched();
        }
    }

    private async Task OnInterruptedAsync(InterruptedMessage interrupted)
    {
        if (interrupted.TurnId != this.currentTurnId)
        {
            return;
        }

        this.currentTurnId = null;
        this.player?.Clear();
        this.telemetry.Complete(interrupted: true);
        if (!this.toolRound && !this.agentDone)
        {
            await VoiceAgentActions.AbortGenerationAsync(
                this.logger, this.conversationId, this.context.Agent.OnAbortGeneration, "pipecat-interrupted").ConfigureAwait(false);
        }
        else if (!this.agentDone)
        {
            this.discardingGeneration = true;
        }

        if (!string.IsNullOrWhiteSpace(interrupted.PlayedText))
        {
            var progress = new PlaybackProgress([interrupted.PlayedText], null, 0.0);
            await VoiceAgentActions.CommitInterruptAsync(
                this.logger, this.conversationId, this.context.Agent.OnTurnInterrupted, progress).ConfigureAwait(false);
        }
    }

    private Task OnTurnFinished(TurnFinishedMessage finished)
    {
        if (finished.TurnId == this.currentTurnId)
        {
            this.currentTurnId = null;
            this.telemetry.Complete(interrupted: false);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: connected to {DialogUri}")]
    private partial void LogConnected(Uri dialogUri);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection closed by cortex-dialog; reconnecting")]
    private partial void LogDisconnected();

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection to {DialogUri} failed ({ErrorType}); retrying")]
    private partial void LogConnectionFailed(Uri dialogUri, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: microphone stream ended: {Error}")]
    private partial void LogPumpEnded(string error);
}
