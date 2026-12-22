using System.Collections.Concurrent;
using System.Net.Http;

using Discord;
using Discord.Audio;
using Discord.Net;
using Discord.WebSocket;
using Cortex.Contained.Contracts.Channels;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.SpeakerId;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging;

using ChannelType = Cortex.Contained.Contracts.Channels.ChannelType;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Full-duplex Discord voice channel handler. The <see cref="IVoiceEngine"/> (cortex-dialog)
/// owns the owner's turn-taking; the handler keeps everything Discord-specific. Voice-out
/// for local notices is a <see cref="VoiceOutPipeline"/> created on join and disposed on leave.
/// </summary>
internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceReplyTarget
{
    // ── Dependencies ─────────────────────────────────────────────────

    private readonly ILogger logger;
    private readonly VoiceHandlerConfig config;
    private readonly ITextToSpeech tts;
    private readonly DiscordSocketClient client;

    // ── Discord audio ────────────────────────────────────────────────

    private IAudioClient? audioClient;
    private AudioOutStream? audioOutStream;
    private bool disposed;

    /// <summary>
    /// Serializes every connect/teardown path — user-join recovery, the
    /// dropped-connection event, gateway-reconnect recovery, and the proactive
    /// "ring" — so no two can call <see cref="JoinVoiceChannelAsync"/> /
    /// <see cref="LeaveVoiceChannelAsync"/> concurrently and double-connect or
    /// leak a pipeline. All external callers go through
    /// <see cref="EnsureConnectedAsync"/> or <see cref="LeaveGatedAsync"/>;
    /// the raw Join/Leave methods are only invoked while this gate is held.
    /// </summary>
    private readonly SemaphoreSlim connectionGate = new(1, 1);

    // ── Transport watchdog (auto-recover silent audio death) ─────────
    //
    // The event-driven recovery paths (audioClient.Disconnected, gateway
    // reconnect, user-join) all missed the 2026-06-28 outage: the audio
    // transport died as a silent "Audio #N: A task was canceled" that raised no
    // Disconnected event and left ConnectionState stale at Connected, so voice
    // was dead for ~14 minutes until a manual rejoin. This watchdog polls
    // liveness and reacts to an out-of-band audio-death log signal so a silent
    // death heals on its own. See VoiceWatchdogDecision for the (tested) policy.

    /// <summary>Watchdog poll interval.</summary>
    private static readonly TimeSpan WatchdogTickInterval = TimeSpan.FromSeconds(10);

    /// <summary>Minimum gap between forced reconnects — guards against a reconnect storm.</summary>
    private static readonly TimeSpan WatchdogForceCooldown = TimeSpan.FromSeconds(25);

    private readonly TimeProvider timeProvider;
    private readonly CancellationTokenSource watchdogCts = new();
    private Task? watchdogTask;

    /// <summary>
    /// Set when an audio-transport-death log line is observed (via
    /// <see cref="NotifyAudioTransportSuspectDead"/>); consumed by the next
    /// watchdog tick to force a reconnect even when <c>ConnectionState</c> lies.
    /// </summary>
    private volatile bool suspectDead;

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks of the last forced reconnect (0 = never).</summary>
    private long lastForcedReconnectTicks;

    // ── DAVE/MLS join-race recovery (auto-heal silent, undecryptable audio) ──
    //
    // The 2026-06-29 outage: the proactive "ring" pulls the bot into voice at
    // nearly the same instant the linked user joins; Discord's DAVE/MLS
    // add-proposal for that user fails ("Unexpected user ID in add proposal"),
    // wedging the E2EE group. The bot then transmits audio the listener cannot
    // decrypt — synthesis/pacing/transmission all "succeed" while the user hears
    // silence — and the session never self-heals. A full leave+rejoin rebuilds
    // the MLS group cleanly with the user present (user-confirmed manual fix).
    // We detect a join-race MLS failure (see DaveMlsRecoveryPolicy) and force one
    // clean rejoin via the existing watchdog/ForceReconnect machinery, then
    // re-speak the proactive message that was lost into the dead epoch.

    /// <summary>Window after a (re)join within which an MLS failure is attributed
    /// to the join race and arms recovery. Outside it, MLS proposals are
    /// treated as benign epoch churn.</summary>
    private static readonly TimeSpan DaveMlsJoinRaceWindow = TimeSpan.FromSeconds(20);

    /// <summary>Grace period after an armed MLS failure during which the DAVE welcome
    /// may still land and establish the group. Only if no
    /// <see cref="DaveLifecycleEvent.SessionReady"/> arrives within it do we rejoin.
    /// Every MLS failure observed in production healed within ~60&#160;ms; 5&#160;s is a
    /// wide margin. See <see cref="DaveMlsRecoveryPolicy"/>.</summary>
    private static readonly TimeSpan DaveMlsSettleWindow = TimeSpan.FromSeconds(5);

    /// <summary>How long a DAVE handshake may sit unfinished, with the user present,
    /// before the session is treated as wedged. A healthy handshake completes in under
    /// ~100&#160;ms. See <see cref="DaveHandshakeStallPolicy"/>.</summary>
    private static readonly TimeSpan DaveHandshakeStallWindow = TimeSpan.FromSeconds(30);

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks of the last successful
    /// (re)join (0 = never joined). Used to scope MLS-failure recovery to the
    /// join-race window.</summary>
    private long lastJoinTicks;

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks of an armed join-race DAVE
    /// MLS failure (0 = not armed), set by <see cref="NotifyDaveSessionSuspect"/>.
    /// The watchdog only acts on it when no <see cref="daveSessionReadyTicks"/> has
    /// landed since — an MLS failure that heals itself must never force a rejoin.</summary>
    private long daveMlsFailureTicks;

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks of the last DAVE handshake
    /// start (0 = DAVE never initialised, e.g. encryption disabled).</summary>
    private long daveHandshakeStartedTicks;

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks of the last DAVE
    /// session-ready milestone (0 = never). Proves the MLS group is keyed in both
    /// directions.</summary>
    private long daveSessionReadyTicks;

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks of the first watchdog tick
    /// that confirmed an unfinished DAVE handshake while the user was present
    /// (0 = not currently stalling). Latched so an empty channel — where Discord
    /// performs no protocol transition at all — can never trip the stall watchdog.</summary>
    private long daveHandshakeStallSinceTicks;

    /// <summary>Text of the most recent proactive message, kept so it can be
    /// re-spoken after a DAVE-triggered rejoin (the original played into a wedged,
    /// undecryptable epoch). Null when there is nothing to replay.</summary>
    private volatile string? pendingProactiveReplay;

    /// <summary>Language hint that accompanied <see cref="pendingProactiveReplay"/>.</summary>
    private volatile string? pendingProactiveReplayHint;

    /// <summary><see cref="TimeProvider.GetUtcNow"/> ticks when
    /// <see cref="pendingProactiveReplay"/> was set — bounds replay staleness.</summary>
    private long pendingProactiveReplayTicks;

    // ── DAVE inbound decrypt-flood recovery (auto-heal a deaf bot) ────
    //
    // The 2026-07-08 outage: a join-race-seeded MLS ratchet desync makes inbound
    // audio fail to decrypt in bursts whenever the user resumes speaking, so the
    // bot hears nothing and never replies while the transport reports Connected.
    // We accumulate decrypt failures (reset by any successful commit) and force
    // one clean rejoin once the flood is sustained. See DaveDecryptFloodPolicy.

    /// <summary>Accumulated decrypt failures past which a sustained flood is suspected.</summary>
    private const long DecryptFloodThreshold = 50;

    /// <summary>Minimum age of the flood before forcing a rejoin (~13x faster than
    /// the user's manual recovery, well clear of transient epoch-transition bursts).</summary>
    private static readonly TimeSpan DecryptFloodMinWindow = TimeSpan.FromSeconds(30);

    private readonly DaveDecryptBurstTracker decryptBurstTracker = new();

    // ── Voice-out pipeline (one per voice session) ───────────────────

    /// <summary>
    /// Owns the sentence queue, audio queue, producer/playback loops, and lifetime CTS.
    /// Created on join, disposed on leave. Null while the bot is not in voice.
    /// </summary>
    private volatile VoiceOutPipeline? voiceOut;

    // ── Per-session cancellation ─────────────────────────────────────

    /// <summary>Cancelled when the bot leaves the voice channel. Cancels all per-user receive loops.</summary>
    private CancellationTokenSource? sessionCts;

    /// <summary>Wakes the STT/TTS sidecars when the owner joins (throttled).</summary>
    private readonly VoiceWarmup warmup;

    /// <summary>The cortex-dialog engine: owns the owner's turn-taking.</summary>
    internal readonly IVoiceEngine engine;

    // ── Proactive delivery ───────────────────────────────────────────

    /// <summary>Voice invite TTL for the proactive "ring" DM (1 minute).</summary>
    private static readonly TimeSpan ProactiveRingTtl = TimeSpan.FromMinutes(1);

    /// <summary>Per-handler cap on queued proactive messages while a ring is active.</summary>
    private const int ProactiveQueueCap = 5;

    private readonly ProactiveVoiceCoordinator proactiveCoordinator;

    /// <summary>The voice-id enrollment wizard (channel lock).</summary>
    private readonly VoiceEnrollmentWizard enrollment;

    // ── Constructor ──────────────────────────────────────────────────

    public DiscordVoiceHandler(
        ILogger logger,
        VoiceHandlerConfig config,
        ISpeechToText stt,
        ITextToSpeech tts,
        DiscordSocketClient client,
        VoiceAgentCallbacks agent)
    {
        this.logger = logger;
        this.config = config;
        this.tts = tts;
        this.client = client;
        this.timeProvider = TimeProvider.System;
        this.warmup = new VoiceWarmup(stt, tts, this.timeProvider, logger, () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey), config.DialogRecovery);
        this.enrollment = new VoiceEnrollmentWizard(config, (text, ct) => this.EnqueueProactiveAsync(text, languageHint: "en", ct: ct), logger);
        this.engine = VoiceEngineFactory.Create(new VoiceEngineContext(
            config, logger, this.timeProvider, agent, this.DisplayNameOf, this.EngineHooks()));

        var proactiveDms = new ProactiveDmSender(client, config, tts, logger, ProactiveRingTtl, this.LanguageChannelKey);
        this.proactiveCoordinator = new ProactiveVoiceCoordinator(
            joinVoice: _ => EnsureConnectedAsync("proactive-ring"),
            createInvite: proactiveDms.CreateVoiceInviteAsync,
            sendRingDm: proactiveDms.SendRingDmAsync,
            sendVoiceMessageDm: proactiveDms.SendVoiceMessageDmAsync,
            speak: SpeakProactiveAsync,
            leaveVoice: _ => LeaveGatedAsync(),
            ringTtl: ProactiveRingTtl,
            queueCap: ProactiveQueueCap,
            logger: logger,
            timeProvider: this.timeProvider);

        // Long-lived watchdog: heals a silently-dead audio transport that the
        // event-driven recovery paths miss. Runs for the handler's lifetime;
        // no-ops while there is no live session to heal.
        this.watchdogTask = Task.Run(() => WatchdogLoopAsync(this.watchdogCts.Token));
    }

    /// <summary>The tenant ID this handler is associated with.</summary>
    public string TenantId => this.config.TenantId;

    /// <summary>
    /// Channel key used to address this handler in
    /// <see cref="ChannelLanguageStore"/>. Identical in shape to
    /// <see cref="VoiceConversationId"/> by design so logs/state are easy to
    /// correlate, but the key is intentionally distinct from the agent
    /// conversation id — it identifies the TTS routing channel, not the LLM
    /// session.
    /// </summary>
    internal string LanguageChannelKey => $"discord-voice-{this.config.TenantId}";

    // ── Public API ───────────────────────────────────────────────────

    /// <summary>
    /// Whether the bot has a <em>live</em> voice connection. Reflects the real
    /// audio-transport state, not merely that an <see cref="IAudioClient"/>
    /// reference exists: a Discord gateway reconnect tears down the voice
    /// transport but leaves <see cref="audioClient"/> non-null. Treating that
    /// stale reference as "connected" stranded Discord voice on 2026-05-15
    /// (bot never rejoined, never received audio, never replied).
    /// </summary>
    public bool IsConnected => VoiceConnectionState.IsAlive(this.audioClient?.ConnectionState);

    /// <summary>
    /// True when the linked user is currently a member of the configured voice channel,
    /// queried authoritatively via Discord REST (bypassing the gateway voice-state cache,
    /// which can drift across gateway reconnects). Falls back to cache on transport errors.
    /// </summary>
    private async Task<bool> IsUserInTargetChannelAsync(CancellationToken ct)
    {
        var guild = this.client.GetGuild(this.config.GuildId);
        if (guild is null)
        {
            return false;
        }

        try
        {
            var voiceState = await guild.GetUserVoiceStateAsync(
                this.config.LinkedUserId,
                new RequestOptions { CancelToken = ct }).ConfigureAwait(false);

            return voiceState?.VoiceChannelId == this.config.VoiceChannelId;
        }
        catch (Exception ex) when (ex is HttpRequestException
            or TimeoutException
            or TaskCanceledException
            or HttpException
            or RateLimitedException)
        {
            this.LogVoiceStateRestFallback(ex.Message);
            return this.IsUserInTargetChannelFromCache();
        }
    }

    /// <summary>
    /// Cache-only voice-presence check. Used as a fallback when the REST query fails.
    /// </summary>
    private bool IsUserInTargetChannelFromCache()
    {
        var guild = this.client.GetGuild(this.config.GuildId);
        var channel = guild?.GetVoiceChannel(this.config.VoiceChannelId);
        return channel?.Users.Any(u => u.Id == this.config.LinkedUserId) ?? false;
    }

    /// <summary>
    /// Deliver a proactive message to the voice channel. When the user is already
    /// in the voice channel, the message is spoken immediately via TTS (existing
    /// fast path). When the user is absent, a "ring" is started: bot joins the
    /// voice channel, creates a short-lived invite, DMs the invite to the linked
    /// user, and queues the message. If the user joins within the TTL, the queue
    /// is drained via TTS. Otherwise each queued message is delivered as an
    /// OGG/Opus attachment DM and the bot leaves.
    /// </summary>
    public async Task<ProactiveOutcome> EnqueueProactiveAsync(string text, string? languageHint = null, CancellationToken ct = default)
    {
        var userInVoice = await this.IsUserInTargetChannelAsync(ct).ConfigureAwait(false);
        return await this.proactiveCoordinator.EnqueueAsync(text, userInVoice, ct, languageHint).ConfigureAwait(false);
    }

    /// <summary>Begin the deterministic enrollment wizard on this voice channel (<see cref="VoiceEnrollmentWizard.StartAsync"/>).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task StartEnrollmentWizardAsync(CancellationToken cancellationToken = default) => this.enrollment.StartAsync(cancellationToken);

    /// <summary>
    /// Arm the wizard to start automatically the next time the linked user joins the
    /// configured voice channel. Used when <c>/voice-id enroll</c> is run while the
    /// user is not yet in voice — the bot rings them in, and the wizard begins on join.
    /// </summary>
    public void ArmPendingEnrollment() => this.enrollment.ArmPending();

    /// <summary>
    /// Handle a user voice state update. When the user joins the configured voice channel,
    /// the bot joins too. When the user leaves, the bot leaves.
    /// </summary>
    public Task HandleVoiceStateUpdatedAsync(SocketUser user, SocketVoiceState before, SocketVoiceState after)
    {
        if (user.IsBot)
        {
            return Task.CompletedTask;
        }

        // Only respond to the tenant's linked Discord user
        if (user.Id != this.config.LinkedUserId)
        {
            return Task.CompletedTask;
        }

        var targetVoiceChannelId = this.config.VoiceChannelId;

        var joinedTarget = after.VoiceChannel?.Id == targetVoiceChannelId;
        var leftTarget = before.VoiceChannel?.Id == targetVoiceChannelId
                         && after.VoiceChannel?.Id != targetVoiceChannelId;

        var otherNonBotUsersPresent = before.VoiceChannel is SocketVoiceChannel leftChannel
            && leftChannel.ConnectedUsers.Any(u => !u.IsBot);

        var action = VoiceStateRouter.Route(joinedTarget, leftTarget, IsConnected, otherNonBotUsersPresent);

        // Fire-and-forget: the join path awaits ConnectAsync which needs gateway
        // events (VOICE_SERVER_UPDATE) to complete. Awaiting here would deadlock
        // because this handler runs on the gateway dispatch thread.
        switch (action)
        {
            case VoiceStateAction.JoinAndDrainProactive:
                this.LogUserJoinedVoice(user.Username, targetVoiceChannelId);
                _ = this.warmup.TryStart("user-joined");
                _ = Task.Run(async () =>
                {
                    await EnsureConnectedAsync("user-joined").ConfigureAwait(false);
                    await this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None).ConfigureAwait(false);
                    await this.enrollment.MaybeStartPendingAsync().ConfigureAwait(false);
                });
                break;

            case VoiceStateAction.DrainProactive:
                // Bot already connected (proactive ring in progress). User accepted
                // the invite — drain any queued proactive messages via TTS.
                this.LogUserJoinedVoice(user.Username, targetVoiceChannelId);
                _ = this.warmup.TryStart("user-joined");
                _ = Task.Run(async () =>
                {
                    await this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None).ConfigureAwait(false);
                    await this.enrollment.MaybeStartPendingAsync().ConfigureAwait(false);
                });
                break;

            case VoiceStateAction.Leave:
                this.LogUserLeftVoice(user.Username, targetVoiceChannelId);
                _ = Task.Run(LeaveGatedAsync);
                break;

            case VoiceStateAction.None:
            default:
                break;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Ensures a live voice connection exists, recovering from a stale audio
    /// client left behind by a gateway reconnect. No-op when already connected.
    /// Serialized via <see cref="connectionGate"/> so concurrent triggers
    /// (user-join, dropped-connection event, gateway reconnect) cannot
    /// double-connect.
    /// </summary>
    private async Task EnsureConnectedAsync(string trigger)
    {
        if (this.disposed || IsConnected)
        {
            return;
        }

        await this.connectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.disposed || IsConnected)
            {
                return;
            }

            this.LogVoiceRecovering(trigger);

            // Drop a stale/dead client (non-null but not Connected) before rejoining.
            if (this.audioClient is not null)
            {
                await LeaveVoiceChannelAsync().ConfigureAwait(false);
            }

            await JoinVoiceChannelAsync(this.config.VoiceChannelId).ConfigureAwait(false);
        }
        finally
        {
            this.connectionGate.Release();
        }
    }

    /// <summary>
    /// Leave the voice channel under <see cref="connectionGate"/> so a leave
    /// (user left, or proactive-ring fallback) cannot race a concurrent
    /// connect/recovery. Safe when not connected — the teardown no-ops.
    /// </summary>
    private async Task LeaveGatedAsync()
    {
        // The user is leaving the channel — release any active wizard lock so it
        // cannot get stuck holding the channel.
        this.enrollment.End();

        await this.connectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await LeaveVoiceChannelAsync().ConfigureAwait(false);
        }
        finally
        {
            this.connectionGate.Release();
        }
    }

    /// <summary>
    /// Discord raises this when the voice transport drops (commonly as a
    /// side-effect of a gateway reconnect). Tear down the dead client and
    /// rejoin if the linked user is still in the channel — otherwise voice
    /// stays silently dead until a manual rejoin (the 2026-05-15 outage).
    /// </summary>
    private Task OnAudioClientDisconnected(Exception ex)
    {
        this.LogVoiceConnectionLost(ex?.Message ?? "unknown");

        _ = Task.Run(async () =>
        {
            try
            {
                if (await IsUserInTargetChannelAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    await EnsureConnectedAsync("connection-lost").ConfigureAwait(false);
                    await this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    // User absent — drop the dead client so a later join reconnects cleanly.
                    await LeaveGatedAsync().ConfigureAwait(false);
                }
            }
            catch (Exception recoveryEx)
            {
                this.LogVoiceRecoveryFailed("connection-lost", recoveryEx.Message);
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Called by <see cref="DiscordChannel"/> after the gateway reconnects. A
    /// reconnect silently kills the voice transport; if the linked user is
    /// still in the channel, rejoin so audio receive resumes without the user
    /// having to leave and come back.
    /// </summary>
    public Task OnGatewayReconnectedAsync()
    {
        if (this.disposed)
        {
            return Task.CompletedTask;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (await IsUserInTargetChannelAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    await EnsureConnectedAsync("gateway-reconnect").ConfigureAwait(false);
                    await this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception recoveryEx)
            {
                this.LogVoiceRecoveryFailed("gateway-reconnect", recoveryEx.Message);
            }
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Called by <see cref="DiscordChannel"/> when an audio-transport-death log
    /// line is observed (e.g. <c>Audio #N: A task was canceled</c>). Flags the
    /// transport as suspect so the next watchdog tick forces a reconnect even if
    /// <c>ConnectionState</c> still (falsely) reports <c>Connected</c>.
    /// </summary>
    public void NotifyAudioTransportSuspectDead()
    {
        if (this.disposed)
        {
            return;
        }

        this.suspectDead = true;
    }

    /// <summary>
    /// Called by <see cref="DiscordChannel"/> when a DAVE <c>MLS Failure</c> log
    /// line is observed. When the failure lands inside the join-race window after
    /// a (re)join, the encrypted group may be wedged so the listener can't decrypt
    /// our audio (the 2026-06-29 silent-voice outage) — arm recovery.
    /// <para>
    /// Arming is <em>not</em> a decision to rejoin. Discord usually follows the failure
    /// with a welcome that establishes the group milliseconds later, and tearing down
    /// that healthy session is what caused the 2026-08-19 100-minute outage. The
    /// watchdog only acts if no <see cref="NotifyDaveSessionReady"/> arrives within
    /// <see cref="DaveMlsSettleWindow"/>. MLS proposals outside the join-race window
    /// are normal epoch churn and ignored. See <see cref="DaveMlsRecoveryPolicy"/>.
    /// </para>
    /// </summary>
    public void NotifyDaveSessionSuspect()
    {
        if (this.disposed)
        {
            return;
        }

        var joinTicks = Interlocked.Read(ref this.lastJoinTicks);
        var nowTicks = this.timeProvider.GetUtcNow().UtcTicks;
        if (DaveMlsRecoveryPolicy.ShouldArm(joinTicks != 0, nowTicks - joinTicks, DaveMlsJoinRaceWindow.Ticks))
        {
            Interlocked.Exchange(ref this.daveMlsFailureTicks, nowTicks);
        }
    }

    /// <summary>
    /// Called by <see cref="DiscordChannel"/> when a DAVE/MLS session is initialised
    /// and our key package is sent. Starts the handshake-stall clock and invalidates any
    /// previous session-ready milestone, since a fresh handshake must prove itself again.
    /// </summary>
    public void NotifyDaveHandshakeStarted()
    {
        if (this.disposed)
        {
            return;
        }

        Interlocked.Exchange(ref this.daveHandshakeStartedTicks, this.timeProvider.GetUtcNow().UtcTicks);
        Interlocked.Exchange(ref this.daveSessionReadyTicks, 0);
        Interlocked.Exchange(ref this.daveHandshakeStallSinceTicks, 0);
    }

    /// <summary>
    /// Called by <see cref="DiscordChannel"/> when the DAVE protocol transition is
    /// prepared — the MLS group is established and both the per-sender decryptor
    /// ratchets and our encryptor ratchet are installed. This is the authoritative
    /// proof that the encrypted session is usable in both directions, and it both
    /// disarms a transient MLS failure and clears the handshake-stall clock.
    /// </summary>
    public void NotifyDaveSessionReady()
    {
        if (this.disposed)
        {
            return;
        }

        Interlocked.Exchange(ref this.daveSessionReadyTicks, this.timeProvider.GetUtcNow().UtcTicks);
        Interlocked.Exchange(ref this.daveHandshakeStallSinceTicks, 0);
    }

    /// <summary>
    /// Called for each inbound DAVE decrypt-failure log line (from
    /// <see cref="DiscordChannel.OnDiscordLog"/>). Feeds the burst tracker that
    /// drives decrypt-flood recovery and the diagnostic summary log.
    /// </summary>
    internal void NotifyDecryptFailure(ulong userId, string resultCode)
    {
        // DiscordChannel.OnDiscordLog broadcasts every decrypt-failure log line to
        // ALL voice handlers (the log has no per-tenant routing), so without this
        // guard a bystander's — or another tenant's — DAVE desync could trip this
        // handler's flood watchdog and force-reconnect a healthy linked-user
        // session. LinkedUserId == 0 means no link is configured (single-user
        // setups without an explicit link); preserve today's behaviour there and
        // record everyone.
        if (this.config.LinkedUserId != 0 && userId != this.config.LinkedUserId)
        {
            return;
        }

        this.decryptBurstTracker.RecordFailure(userId, resultCode, this.timeProvider.GetUtcNow().UtcTicks);
    }

    /// <summary>
    /// Unconditional teardown + rejoin under <see cref="connectionGate"/>. Unlike
    /// <see cref="EnsureConnectedAsync"/> it does NOT early-return when
    /// <see cref="IsConnected"/> is true — that is the whole point, since a silent
    /// audio death can leave a stale <c>Connected</c> state. Cooldown is enforced
    /// by the caller (the watchdog) via <see cref="VoiceWatchdogDecision"/>.
    /// </summary>
    private async Task ForceReconnectAsync(string trigger)
    {
        if (this.disposed)
        {
            return;
        }

        await this.connectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.disposed)
            {
                return;
            }

            this.LogVoiceRecovering(trigger);

            if (this.audioClient is not null)
            {
                await LeaveVoiceChannelAsync().ConfigureAwait(false);
            }

            await JoinVoiceChannelAsync(this.config.VoiceChannelId).ConfigureAwait(false);
        }
        finally
        {
            this.connectionGate.Release();
        }
    }

    /// <summary>
    /// Watchdog loop. Ticks every <see cref="WatchdogTickInterval"/> for the
    /// handler's lifetime and heals a silently-dead audio transport. Steady-state
    /// cost is one cheap <c>ConnectionState</c> read per tick — the (REST)
    /// user-presence check only runs when the transport already looks dead or is
    /// flagged suspect.
    /// </summary>
    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(WatchdogTickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await WatchdogTickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    this.LogVoiceRecoveryFailed("watchdog", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Handler disposing — normal shutdown.
        }
    }

    private async Task WatchdogTickAsync(CancellationToken ct)
    {
        var client = this.audioClient;

        // No live session to heal (never joined / cleanly left). Cold joins stay
        // event-driven (user-join / proactive ring) — the watchdog only revives a
        // dead-or-suspect existing client, it never drags the bot into voice.
        if (client is null)
        {
            this.suspectDead = false;
            return;
        }

        var isConnected = VoiceConnectionState.IsAlive(client.ConnectionState);
        var audioDeathSuspect = this.suspectDead;

        var nowTicksForFlood = this.timeProvider.GetUtcNow().UtcTicks;

        // An armed MLS failure only counts if the group never (re)established itself
        // afterwards. Discord routinely follows the failure with a welcome that fixes
        // it within milliseconds; acting on that is what wedged voice for 100 minutes
        // on 2026-08-19.
        var daveSuspect = DaveMlsRecoveryPolicy.ShouldRecover(
            armedTicks: Interlocked.Read(ref this.daveMlsFailureTicks),
            sessionReadyTicks: Interlocked.Read(ref this.daveSessionReadyTicks),
            nowTicks: nowTicksForFlood,
            settleWindowTicks: DaveMlsSettleWindow.Ticks);

        // A DAVE handshake that started but never completed leaves the bot deaf while
        // the transport still reports Connected and every failure counter stays at 0.
        // Cheap local check here; the latch below only starts once the user is
        // confirmed present, so an empty channel (no protocol transition by design)
        // never trips it.
        var handshakeUnhealed = isConnected && DaveHandshakeStallPolicy.IsUnhealed(
            Interlocked.Read(ref this.daveHandshakeStartedTicks),
            Interlocked.Read(ref this.daveSessionReadyTicks));

        var floodProbe = this.decryptBurstTracker.WorstActive(nowTicksForFlood);
        var floodCandidate = DaveDecryptFloodPolicy.ShouldRecover(
            userPresent: true, // real user-presence confirmed after the gate
            failuresSinceCommit: floodProbe.FailuresSinceReset,
            ticksSinceFirstFailure: floodProbe.TicksSinceFirstFailure,
            floodThreshold: DecryptFloodThreshold,
            minWindowTicks: DecryptFloodMinWindow.Ticks);

        var suspect = audioDeathSuspect || daveSuspect || floodCandidate || handshakeUnhealed;

        // Healthy and no death/MLS/flood/handshake signal — the cheap steady-state path, no REST call.
        if (isConnected && !suspect)
        {
            return;
        }

        var userPresent = await IsUserInTargetChannelAsync(ct).ConfigureAwait(false);
        var floodSuspect = floodCandidate && userPresent;
        var nowTicks = this.timeProvider.GetUtcNow().UtcTicks;

        // Latch the stall clock only while the user is actually present and the
        // handshake is still unfinished; any completion or departure clears it.
        if (handshakeUnhealed && userPresent)
        {
            Interlocked.CompareExchange(ref this.daveHandshakeStallSinceTicks, nowTicks, 0);
        }
        else
        {
            Interlocked.Exchange(ref this.daveHandshakeStallSinceTicks, 0);
        }

        var handshakeStallSuspect = DaveHandshakeStallPolicy.ShouldRecover(
            Interlocked.Read(ref this.daveHandshakeStallSinceTicks),
            nowTicks,
            DaveHandshakeStallWindow.Ticks);

        var action = VoiceWatchdogDecision.Decide(
            userPresent,
            isConnected,
            audioDeathSuspect || daveSuspect || floodSuspect || handshakeStallSuspect,
            this.lastForcedReconnectTicks,
            nowTicks,
            WatchdogForceCooldown.Ticks);

        switch (action)
        {
            case WatchdogAction.Reconnect:
                await EnsureConnectedAsync("watchdog").ConfigureAwait(false);
                this.suspectDead = false;
                Interlocked.Exchange(ref this.daveMlsFailureTicks, 0);
                Interlocked.Exchange(ref this.daveHandshakeStallSinceTicks, 0);
                break;

            case WatchdogAction.ForceReconnect:
                this.lastForcedReconnectTicks = nowTicks;

                if (handshakeStallSuspect)
                {
                    this.LogDaveHandshakeStall(
                        (int)TimeSpan.FromTicks(nowTicks - Interlocked.Read(ref this.daveHandshakeStartedTicks)).TotalMilliseconds);
                }

                // A wedged MLS group reports a healthy transport, so it surfaces
                // here as a force-reconnect just like a silent audio death. Label
                // the trigger by cause, and — when the cause was an MLS failure —
                // re-speak the proactive message that played into the dead epoch.
                await ForceReconnectAsync(
                    ForceReconnectTrigger.Resolve(daveSuspect, floodSuspect, handshakeStallSuspect)).ConfigureAwait(false);
                this.suspectDead = false;
                Interlocked.Exchange(ref this.daveMlsFailureTicks, 0);
                Interlocked.Exchange(ref this.daveHandshakeStallSinceTicks, 0);

                // Log the shape of any run that was active *at* the forced
                // reconnect — the exact scenario this watchdog targets — so the
                // burst-summary diagnostic isn't silently dropped just because
                // the run was ended by a rejoin instead of a successful commit.
                var endedBursts = this.decryptBurstTracker.ResetAll(nowTicksForFlood);
                foreach (var s in endedBursts)
                {
                    this.LogDecryptBurstEnded(s.UserId, s.FailureCount, s.DurationMs, s.ResultCode);
                }

                if (daveSuspect)
                {
                    await ReplayPendingProactiveAsync(nowTicks).ConfigureAwait(false);
                }

                break;

            case WatchdogAction.None:
            default:
                // User absent with a dead client: drop the stale client so a later
                // join reconnects cleanly (mirrors OnAudioClientDisconnected) and so
                // the watchdog stops REST-probing a connection nobody is waiting on.
                if (!userPresent && !isConnected)
                {
                    await LeaveGatedAsync().ConfigureAwait(false);
                }

                this.suspectDead = false;
                // NOTE: daveMlsFailureTicks / daveHandshakeStallSinceTicks are
                // intentionally NOT cleared here. When a force is blocked only by the
                // cooldown, they must persist so a later tick still heals the wedged
                // session; JoinVoiceChannelAsync clears the MLS arming on the next
                // successful (re)join, and a DAVE session-ready milestone clears the
                // stall latch.
                break;
        }
    }

    /// <summary>Forwards a text chunk of the agent's streamed reply to the engine.</summary>
    public void AcceptTextChunk(string chunk) => this.engine.OnAgentText(chunk);

    /// <summary>
    /// A pre-tool text segment completed (the agent is about to run a tool): the engine speaks
    /// its unfinished sentence now, but the response stays open until the final reply completes.
    /// </summary>
    public void FlushPendingSentence() => this.engine.OnAgentSegmentEnd();

    /// <summary>The final LLM streaming response is finalized: the engine ends the reply.</summary>
    public void FlushAccumulator() => this.engine.OnAgentDone();

    /// <summary>
    /// Speak a text message: through the engine, or through the handler's own voice-out
    /// pipeline when the engine cannot speak now.
    /// Returns as soon as the text is enqueued — synthesis and playback happen on
    /// the pipeline's background loops. Cancellation is bound to the voice session
    /// lifetime (the pipeline's own CTS). The <paramref name="ct"/> parameter is
    /// accepted for API compatibility only.
    /// </summary>
    /// <param name="text">The text to speak.</param>
    /// <param name="languageHint">Optional ISO 639-1 language code forwarded
    /// directly to TTS synthesis for this message, overriding the channel's
    /// sticky current language. Used for wizard prompts that must remain in
    /// English regardless of recent conversation language.</param>
    /// <param name="ct">Cancellation token (API-compat only — see remarks).</param>
    public Task SendVoiceAsync(string text, string? languageHint = null, CancellationToken ct = default)
    {
        if (this.engine.TrySpeak(text, languageHint))
        {
            return Task.CompletedTask;
        }

        if (this.voiceOut is not { } pipeline)
        {
            throw new VoiceNotConnectedException("Bot is not connected to a voice channel");
        }

        if (!pipeline.TryEnqueue(text, languageHint))
        {
            throw new VoiceNotConnectedException("Voice session is disposing");
        }

        return Task.CompletedTask;
    }

    /// <summary>Speak a proactive message (a greeting, a reminder, a ring-drain).</summary>
    private async Task SpeakProactiveAsync(string text, string? languageHint, CancellationToken ct)
    {
        // Remember this message so it can be re-spoken if a join-race MLS failure
        // wedges the encrypted session and the watchdog forces a clean rejoin —
        // otherwise the user is promised a delivery they never hear.
        this.pendingProactiveReplay = text;
        this.pendingProactiveReplayHint = languageHint;
        Interlocked.Exchange(ref this.pendingProactiveReplayTicks, this.timeProvider.GetUtcNow().UtcTicks);

        await this.SendVoiceAsync(text, languageHint, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-speak the most recent proactive message after a DAVE-triggered rejoin.
    /// Bounds staleness to roughly the join-race window so an old message cannot
    /// resurface on an unrelated later reconnect. No-op when nothing is pending or
    /// the pending message is too old. Runs on the watchdog thread after
    /// <see cref="ForceReconnectAsync"/> has re-established a clean session.
    /// </summary>
    private async Task ReplayPendingProactiveAsync(long nowTicks)
    {
        var text = this.pendingProactiveReplay;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var age = nowTicks - Interlocked.Read(ref this.pendingProactiveReplayTicks);
        var maxAgeTicks = DaveMlsJoinRaceWindow.Ticks * 3;
        if (age < 0 || age > maxAgeTicks)
        {
            this.pendingProactiveReplay = null;
            return;
        }

        var hint = this.pendingProactiveReplayHint;
        this.pendingProactiveReplay = null;

        try
        {
            await this.SpeakProactiveAsync(text, hint, CancellationToken.None).ConfigureAwait(false);
            this.LogDaveProactiveReplay(text.Length);
        }
        catch (VoiceNotConnectedException ex)
        {
            // The fresh session dropped again before we could replay — leave it to
            // the next watchdog cycle rather than crash the loop.
            this.LogVoiceGreetingSkipped(ex.Message);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;

        // Stop the watchdog before tearing down the connection so it cannot race
        // a reconnect against the teardown below.
        await this.watchdogCts.CancelAsync().ConfigureAwait(false);
        if (this.watchdogTask is { } task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.LogVoiceRecoveryFailed("watchdog-shutdown", ex.Message);
            }
        }

        this.watchdogCts.Dispose();

        this.enrollment.Dispose();
        await LeaveVoiceChannelAsync().ConfigureAwait(false);
        this.connectionGate.Dispose();
    }

    // ── Voice channel lifecycle ──────────────────────────────────────

    private async Task JoinVoiceChannelAsync(ulong voiceChannelId)
    {
        try
        {
            var guild = this.client.GetGuild(this.config.GuildId);
            if (guild is null)
            {
                this.LogVoiceJoinFailed($"Guild {this.config.GuildId} not found");
                return;
            }

            var voiceChannel = guild.GetVoiceChannel(voiceChannelId);
            if (voiceChannel is null)
            {
                this.LogVoiceJoinFailed($"Voice channel {voiceChannelId} not found in guild {guild.Name}");
                return;
            }

            // Log bot permissions for diagnostics
            var botUser = guild.CurrentUser;
            if (botUser is not null)
            {
                var perms = botUser.GetPermissions(voiceChannel);
                this.LogVoicePermissions(voiceChannel.Name, perms.Connect, perms.Speak, perms.UseVAD);
            }

            this.LogVoiceJoining(voiceChannel.Name, voiceChannelId);

            this.audioClient = await voiceChannel.ConnectAsync(selfDeaf: false).ConfigureAwait(false);
            this.audioOutStream = this.audioClient.CreatePCMStream(AudioApplication.Mixed, 48000);

            // Subscribe to per-user audio streams
            this.audioClient.StreamCreated += OnAudioStreamCreated;
            this.audioClient.StreamDestroyed += OnAudioStreamDestroyed;
            this.audioClient.Disconnected += OnAudioClientDisconnected;

            // Initialize session CTS — cancelled in LeaveVoiceChannelAsync to stop all receive loops.
            this.sessionCts?.Dispose();
            this.sessionCts = new CancellationTokenSource();

            // One pipeline per voice session. Disposed in LeaveVoiceChannelAsync. The sink is
            // shared: the engine's reply audio is written to the same stream.
            var sink = new SharedAudioOutSink(new DiscordAudioOutSink(this.audioOutStream));
            this.voiceOut = this.CreateVoiceOut(sink);

            await this.engine.StartSessionAsync(sink, this.sessionCts.Token).ConfigureAwait(false);

            // Fresh transport — clear any stale death/MLS suspicion so the watchdog
            // doesn't immediately force another reconnect, and stamp the join time
            // so a join-race MLS failure can be distinguished from later epoch churn.
            //
            // The DAVE handshake ticks are deliberately NOT reset here: Discord.Net
            // logs "Init dave protocol session" while the audio client is connecting,
            // i.e. *before* this bookkeeping runs. Clearing them would erase the record
            // of the handshake that just started and blind the stall watchdog for the
            // whole session. They are self-scoping instead — each new session emits its
            // own init, which restamps the start and invalidates the previous ready.
            this.suspectDead = false;
            Interlocked.Exchange(ref this.daveMlsFailureTicks, 0);
            var joinNowTicks = this.timeProvider.GetUtcNow().UtcTicks;
            Interlocked.Exchange(ref this.lastJoinTicks, joinNowTicks);

            // Any decrypt-failure run still active across this (re)join is ending
            // here rather than via a successful commit — log its shape too so the
            // burst-summary diagnostic covers this path as well.
            var endedBurstsOnJoin = this.decryptBurstTracker.ResetAll(joinNowTicks);
            foreach (var s in endedBurstsOnJoin)
            {
                this.LogDecryptBurstEnded(s.UserId, s.FailureCount, s.DurationMs, s.ResultCode);
            }

            this.LogVoiceJoined(voiceChannel.Name, voiceChannelId);

            // Speak greeting if configured. Best-effort — a greeting failure must not abort the join.
            if (!string.IsNullOrEmpty(this.config.VoiceGreeting))
            {
                try
                {
                    await SendVoiceAsync(this.config.VoiceGreeting, ct: CancellationToken.None).ConfigureAwait(false);
                }
                catch (VoiceNotConnectedException ex)
                {
                    this.LogVoiceGreetingSkipped(ex.Message);
                }
            }

            // Defense-in-depth: if a "ring" was started because the cache said the user
            // wasn't in voice, but the user is actually already in the channel, no
            // VOICE_STATE_UPDATE will fire and OnUserJoinedAsync would never run.
            // Drain unconditionally — OnUserJoinedAsync is a no-op when no ring is active.
            if (await IsUserInTargetChannelAsync(CancellationToken.None).ConfigureAwait(false))
            {
                _ = Task.Run(() => this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None));
            }
        }
        catch (TimeoutException ex)
        {
            this.LogVoiceJoinTimeout(voiceChannelId, ex);
            await CleanupAfterJoinFailureAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogVoiceJoinException(voiceChannelId, ex);
            await CleanupAfterJoinFailureAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The session's voice-out pipeline: speaks local notices and is the fallback when the engine cannot speak.</summary>
    private VoiceOutPipeline CreateVoiceOut(IAudioOutSink sink)
    {
        var voiceOutOptions = new VoiceOutOptions
        {
            OutputGain = this.config.OutputGain,
            SourceSampleRate = this.tts.OutputFormat.SampleRate,
        };
        return new VoiceOutPipeline(
            this.tts,
            sink,
            voiceOutOptions,
            this.logger,
            defaultLanguageHintProvider: () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey),
            noticeGender: this.config.VoiceGender);
    }

    private string DisplayNameOf(ulong userId)
        => this.client.GetUser(userId) is { } u
            ? (u.GlobalName ?? u.Username)
            : userId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What the voice engine borrows from this handler: the wizard, local speech (notices), the channel language.</summary>
    private VoiceEngineHooks EngineHooks() => new(
        this.enrollment.TryCaptureAsync,
        (text, language) => this.voiceOut.TrySpeakNotice(text, language),
        () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey),
        this.ObserveUserLanguage) { IsEnrolling = () => this.enrollment.IsActive, LocalSpeechDrained = () => this.voiceOut?.Drained ?? Task.CompletedTask, OwnerHeard = () => this.decryptBurstTracker.Reset(this.config.LinkedUserId, this.timeProvider.GetUtcNow().UtcTicks), Voices = () => (this.tts as IVoiceCatalog)?.VoiceReferences };

    /// <summary>Updates the channel's sticky language from what the owner said.</summary>
    private void ObserveUserLanguage(string? transcription) => this.ObserveLanguage("user-in", transcription);

    private void ObserveLanguage(string source, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)
            && this.config.LanguageDetector is { } detector
            && this.config.LanguageStore is { } store)
        {
            var result = store.UpdateFromDetection(this.LanguageChannelKey, text, detector, this.config.LanguageSwitchThresholds);
            this.LogLangDetect(source, this.LanguageChannelKey, result);
        }
    }

    private async Task LeaveVoiceChannelAsync()
    {
        await this.engine.StopSessionAsync().ConfigureAwait(false);

        // Dispose the pipeline first — it cancels its own CTS, awaits its loops,
        // disposes the sink (which owns audioOutStream), and drops queued sentences/audio.
        if (this.voiceOut is { } pipeline)
        {
            this.voiceOut = null;
            await pipeline.DisposeAsync().ConfigureAwait(false);
        }

        // The pipeline's sink already disposed the audio stream — just null the reference.
        this.audioOutStream = null;

        if (this.audioClient is not null)
        {
            this.audioClient.StreamCreated -= OnAudioStreamCreated;
            this.audioClient.StreamDestroyed -= OnAudioStreamDestroyed;
            this.audioClient.Disconnected -= OnAudioClientDisconnected;

            try
            {
                await this.audioClient.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.LogVoiceLeaveFailed(ex.Message);
            }

            this.audioClient.Dispose();
            this.audioClient = null;

            this.LogVoiceLeft();
        }

        if (this.sessionCts is not null)
        {
            try
            {
                this.sessionCts.Cancel();
            }
            catch (ObjectDisposedException) { }

            this.sessionCts.Dispose();
            this.sessionCts = null;
        }
    }

    private async Task CleanupAfterJoinFailureAsync()
    {
        await this.engine.StopSessionAsync().ConfigureAwait(false);

        if (this.voiceOut is { } pipeline)
        {
            this.voiceOut = null;
            try
            {
                await pipeline.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.LogVoiceLeaveFailed(ex.Message);
            }
        }

        this.audioOutStream = null;
        if (this.audioClient is not null)
        {
            this.audioClient.Disconnected -= OnAudioClientDisconnected;
            this.audioClient = null;
        }

        if (this.sessionCts is not null)
        {
            try
            {
                this.sessionCts.Cancel();
            }
            catch (ObjectDisposedException) { }

            this.sessionCts.Dispose();
            this.sessionCts = null;
        }
    }

    // ── Receive (per-user audio streams) ─────────────────────────────

    private Task OnAudioStreamCreated(ulong userId, AudioInStream audioStream)
    {
        this.LogAudioStreamCreated(userId);

        // The engine hears only the owner; other speakers are ignored.
        if (userId == this.config.LinkedUserId)
        {
            var ct = this.sessionCts?.Token ?? CancellationToken.None;
            _ = Task.Run(() => this.engine.PumpOwnerAudioAsync(audioStream, ct), ct);
        }

        return Task.CompletedTask;
    }

    private Task OnAudioStreamDestroyed(ulong userId)
    {
        this.LogAudioStreamDestroyed(userId);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The conversation id this voice session uses with the Agent Host. Must be
    /// identical to the id stamped on inbound voice transcripts in
    /// <see cref="TryDispatchUtteranceAsync"/> so the Agent Host's barge-in
    /// history edit lands on the same session the user is talking in.
    /// </summary>
    internal static string VoiceConversationId(string tenantId) => $"discord-voice-{tenantId}";

    // ── LoggerMessage source-generated methods ───────────────────────

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: DAVE handshake never completed after {ElapsedMs}ms — session is wedged (deaf), forcing rejoin")]
    private partial void LogDaveHandshakeStall(int elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {Username} joined voice channel {VoiceChannelId}")]
    private partial void LogUserJoinedVoice(string username, ulong voiceChannelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {Username} left voice channel {VoiceChannelId}")]
    private partial void LogUserLeftVoice(string username, ulong voiceChannelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Joining voice channel {ChannelName} ({VoiceChannelId})")]
    private partial void LogVoiceJoining(string channelName, ulong voiceChannelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Joined voice channel {ChannelName} ({VoiceChannelId})")]
    private partial void LogVoiceJoined(string channelName, ulong voiceChannelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Voice channel {ChannelName} bot permissions: Connect={CanConnect}, Speak={CanSpeak}, UseVAD={CanUseVAD}")]
    private partial void LogVoicePermissions(string channelName, bool canConnect, bool canSpeak, bool canUseVAD);

    [LoggerMessage(Level = LogLevel.Error, Message = "Voice channel {VoiceChannelId} join timed out — check that libsodium native library is present and network allows UDP to Discord voice servers")]
    private partial void LogVoiceJoinTimeout(ulong voiceChannelId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to join voice channel {VoiceChannelId}")]
    private partial void LogVoiceJoinException(ulong voiceChannelId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to join voice channel: {ErrorMessage}")]
    private partial void LogVoiceJoinFailed(string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Left voice channel")]
    private partial void LogVoiceLeft();

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: connection lost ({Reason}) — recovering if user still present")]
    private partial void LogVoiceConnectionLost(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: connection recovering trigger={Trigger}")]
    private partial void LogVoiceRecovering(string trigger);

    [LoggerMessage(Level = LogLevel.Error, Message = "voice-in: connection recovery failed trigger={Trigger}: {Error}")]
    private partial void LogVoiceRecoveryFailed(string trigger, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: re-spoke proactive message after DAVE/MLS rejoin ({Chars} chars)")]
    private partial void LogDaveProactiveReplay(int chars);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to leave voice channel: {ErrorMessage}")]
    private partial void LogVoiceLeaveFailed(string errorMessage);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Audio stream created for user {UserId}")]
    private partial void LogAudioStreamCreated(ulong userId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Audio stream destroyed for user {UserId}")]
    private partial void LogAudioStreamDestroyed(ulong userId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Voice state REST query failed; falling back to gateway cache: {Reason}")]
    private partial void LogVoiceStateRestFallback(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Voice greeting skipped: {Reason}")]
    private partial void LogVoiceGreetingSkipped(string reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "lang-detect src={Source} channel={Channel} text_len={TextLength} top={Candidate} conf={ConfTop:F2} current_before={CurrentBefore} margin={Margin:F2} decision={Decision} current_after={CurrentAfter}")]
    private partial void LogLangDetectMessage(string source, string channel, int textLength, string candidate, double confTop, string currentBefore, double margin, string decision, string currentAfter);

    private void LogLangDetect(string source, string channel, LanguageUpdateResult r)
        => this.LogLangDetectMessage(source, channel, r.TextLength, r.Candidate, r.ConfTop, r.CurrentBefore, r.ConfTop - r.ConfCurrentBefore, r.Switched ? "switch" : "keep", r.CurrentAfter);

    // ── Voice input telemetry (utterance-scoped correlation id) ────────────
    //
    // Each user turn is tagged with an 8-hex-char utterance id from the moment
    // VAD detects speech onset through the end of Whisper transcription. All
    // lines below carry `utt={id}` so a full turn can be pulled out of the log
    // with `grep 'utt=<id>'`. After transcription finishes, the agent's reply
    // has no natural id to thread through — correlate by timestamp.

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: DAVE decrypt burst ended user={UserId} failures={FailureCount} durationMs={DurationMs} code={ResultCode}")]
    private partial void LogDecryptBurstEnded(ulong userId, long failureCount, long durationMs, string resultCode);

    // ── Post-STT dispatch (extracted as internal static for direct testing) ──

    /// <summary>
    /// Outcome of <see cref="TryDispatchUtteranceAsync"/>. Visible to tests via
    /// the existing <c>InternalsVisibleTo</c> entry.
    /// </summary>
    internal enum UtteranceDispatchOutcome
    {
        Dispatched,
        SkippedEmpty,
        SkippedRejected,
    }

    /// <summary>
    /// Decides whether to dispatch the transcript to the agent and, if so,
    /// builds the inbound message and calls <paramref name="onTranscription"/>.
    /// Static so tests can drive it without constructing the full handler.
    /// </summary>
    internal static async Task<UtteranceDispatchOutcome> TryDispatchUtteranceAsync(
        ILogger logger,
        string utteranceId,
        ulong userId,
        int whisperMs,
        string? transcription,
        VoiceGateDecision gateDecision,
        string tenantId,
        string displayName,
        Func<InboundMessage, Task> onTranscription)
    {
        if (string.IsNullOrWhiteSpace(transcription))
        {
            LogStaticWhisperDoneEmpty(logger, utteranceId, userId, whisperMs);
            LogStaticTranscriptionEmpty(logger, userId);
            return UtteranceDispatchOutcome.SkippedEmpty;
        }

        if (!gateDecision.PassesTranscript)
        {
            var rejectScore = gateDecision.Result is VerificationResult.Reject reject ? reject.Score : 0f;
            LogStaticSpeakerIdRejected(logger, utteranceId, tenantId, rejectScore);
            return UtteranceDispatchOutcome.SkippedRejected;
        }

        LogStaticWhisperDone(logger, utteranceId, userId, whisperMs, transcription.Length);
        LogStaticTranscriptionDone(logger, userId, transcription.Length);

        var userIdStr = userId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var inbound = new InboundMessage
        {
            MessageId = $"voice-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            ConversationId = VoiceConversationId(tenantId),
            ChannelId = DiscordChannel.VoiceChannelId,
            ChannelType = ChannelType.Discord,
            Sender = new SenderInfo
            {
                Id = userIdStr,
                DisplayName = displayName,
            },
            Content = new MessageContent
            {
                Text = transcription,
                IsMarkdown = false,
            },
            Timestamp = DateTimeOffset.UtcNow,
            IsGroup = true,
            Properties = new Dictionary<string, string>
            {
                ["voice"] = "true",
                ["tenantId"] = tenantId,
            },
        };

        await onTranscription(inbound).ConfigureAwait(false);
        return UtteranceDispatchOutcome.Dispatched;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: whisper done (empty) utt={UtteranceId} user={UserId} ms={Ms}")]
    private static partial void LogStaticWhisperDoneEmpty(ILogger logger, string utteranceId, ulong userId, int ms);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: transcription empty user={UserId}")]
    private static partial void LogStaticTranscriptionEmpty(ILogger logger, ulong userId);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: speaker-id rejected utt={UtteranceId} tenant={TenantId} score={Score:F3}")]
    private static partial void LogStaticSpeakerIdRejected(ILogger logger, string utteranceId, string tenantId, float score);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: whisper done utt={UtteranceId} user={UserId} ms={Ms} chars={Chars}")]
    private static partial void LogStaticWhisperDone(ILogger logger, string utteranceId, ulong userId, int ms, int chars);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: transcription done user={UserId} chars={Chars}")]
    private static partial void LogStaticTranscriptionDone(ILogger logger, ulong userId, int chars);
}
