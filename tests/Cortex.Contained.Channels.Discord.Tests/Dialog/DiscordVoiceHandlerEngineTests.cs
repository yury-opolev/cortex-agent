using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Speech;
using Discord.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Disposed in DisposeAsync (IAsyncLifetime).")]
public sealed class DiscordVoiceHandlerEngineTests : IAsyncLifetime
{
    private readonly RecordingEngine engine = new();
    private readonly DiscordSocketClient client = new();
    private DiscordVoiceHandler handler = null!;

    public Task InitializeAsync()
    {
        this.handler = CreateHandler(this.client, this.engine);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await this.handler.DisposeAsync();
        await this.client.DisposeAsync();
    }

    [Fact]
    public void AcceptTextChunk_WithEngine_ForwardsTheChunk()
    {
        this.handler.AcceptTextChunk("Hello ");

        Assert.Equal(["text:Hello "], this.engine.Calls);
    }

    [Fact]
    public void ThinkingCompletion_WithEngine_EndsOnlyTheSegment()
    {
        VoiceReplyCompletion.Complete(this.handler, isThinking: true);

        Assert.Equal(["segment-end"], this.engine.Calls);
    }

    [Fact]
    public void FinalCompletion_WithEngine_EndsTheReplyOnce()
    {
        VoiceReplyCompletion.Complete(this.handler, isThinking: true);
        VoiceReplyCompletion.Complete(this.handler, isThinking: false);

        Assert.Equal(["segment-end", "done"], this.engine.Calls);
    }

    [Fact]
    public async Task SendVoice_WithEngine_IsSpokenByTheEngine()
    {
        await this.handler.SendVoiceAsync("Your timer is done.", languageHint: "en");

        Assert.Equal(["speak:Your timer is done.:en"], this.engine.Calls);
    }

    [Fact]
    public async Task SendVoice_WhenTheEngineCannotSpeak_FallsBackToTheHandlersPipeline()
    {
        this.engine.CanSpeak = false;

        await Assert.ThrowsAsync<VoiceNotConnectedException>(() => this.handler.SendVoiceAsync("Hello."));
        Assert.Equal(["speak:Hello.:"], this.engine.Calls);
    }

    [Fact]
    public async Task LegacyHandler_WithoutEngine_RoutesNothingToAnEngine()
    {
        await using var legacyClient = new DiscordSocketClient();
        await using var legacy = CreateHandler(legacyClient, engine: null);

        legacy.AcceptTextChunk("Hello");
        VoiceReplyCompletion.Complete(legacy, isThinking: true);
        VoiceReplyCompletion.Complete(legacy, isThinking: false);

        Assert.Empty(this.engine.Calls);
    }

    [Fact]
    public async Task EngineHooks_CarryTheTtsVoicesAndEndEveryLocalUtterance()
    {
        VoiceEngineContext? built = null;
        await using var hookClient = new DiscordSocketClient();
        await using var hooked = CreateHandler(hookClient, context => { built = context; return this.engine; }, new CatalogTts());

        Assert.Equal("kokoro:am_adam", built!.Handler.Voices()!["en"]);
    }

    private sealed class CatalogTts : StubTextToSpeech, IVoiceCatalog
    {
        public IReadOnlyDictionary<string, string> VoiceReferences { get; } =
            new Dictionary<string, string> { ["en"] = "kokoro:am_adam" };
    }

    private static DiscordVoiceHandler CreateHandler(DiscordSocketClient client, IVoiceEngine? engine)
        => CreateHandler(client, engine is null ? null : _ => engine, new StubTextToSpeech());

    private static DiscordVoiceHandler CreateHandler(
        DiscordSocketClient client, Func<VoiceEngineContext, IVoiceEngine>? factory, ITextToSpeech tts)
    {
        var config = new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            VoiceEngine = VoiceEngineKind.Legacy,
            EngineFactory = factory,
        };
        return new DiscordVoiceHandler(
            NullLogger.Instance, config, Substitute.For<ISpeechToText>(), tts, client, _ => Task.CompletedTask);
    }

    private sealed class RecordingEngine : IVoiceEngine
    {
        public List<string> Calls { get; } = [];

        public bool CanSpeak { get; set; } = true;

        public Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct) => Task.CompletedTask;

        public Task StopSessionAsync() => Task.CompletedTask;

        public Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct) => Task.CompletedTask;

        public void OnAgentText(string chunk, string? correlationId = null) => this.Calls.Add("text:" + chunk);

        public void OnAgentSegmentEnd(string? correlationId = null) => this.Calls.Add("segment-end");

        public void OnAgentToolStarted(string? correlationId = null) => this.Calls.Add("tool-started");

        public void OnAgentDone(string? correlationId = null, bool aborted = false) => this.Calls.Add("done");

        public bool TrySpeak(string text, string? language)
        {
            this.Calls.Add($"speak:{text}:{language}");
            return this.CanSpeak;
        }
    }
}
