using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Speech.SpeakerId;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Channels.Discord.Tests;

public sealed class VoiceEnrollmentWizardTests
{
    private readonly List<string> spoken = [];

    private VoiceEnrollmentWizard Create(ISpeakerEmbedder? embedder) => new(
        new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            SpeakerEmbedder = embedder,
            SubmitVoiceprintAsync = (_, _, _) => Task.CompletedTask,
        },
        (text, _) => { this.spoken.Add(text); return Task.CompletedTask; },
        NullLogger.Instance);

    [Fact]
    public async Task WithoutARunningWizard_AnUtteranceIsNotCaptured()
    {
        using var wizard = this.Create(new FakeEmbedder());

        Assert.False(await wizard.TryCaptureAsync(new short[16000]));
        Assert.False(wizard.IsActive);
    }

    [Fact]
    public async Task ARunningWizard_CapturesUtterances_UntilItEnds()
    {
        using var wizard = this.Create(new FakeEmbedder());

        await wizard.StartAsync();

        Assert.True(wizard.IsActive);
        Assert.Single(this.spoken);
        Assert.True(await wizard.TryCaptureAsync(new short[16000]));
        Assert.True(wizard.End());
        Assert.False(await wizard.TryCaptureAsync(new short[16000]));
    }

    [Fact]
    public async Task APendingWizard_StartsOnTheNextJoinOnly()
    {
        using var wizard = this.Create(new FakeEmbedder());
        wizard.ArmPending();

        await wizard.MaybeStartPendingAsync();
        wizard.End();
        await wizard.MaybeStartPendingAsync();

        Assert.Single(this.spoken);
    }

    [Fact]
    public void WithEngine_CopiesTheGlobalEngineSettings()
    {
        var recovery = Substitute.For<IDialogRecovery>();
        var options = new DiscordChannelOptions
        {
            BotToken = "t",
            VoiceEngine = VoiceEngineKind.Pipecat,
            DialogUri = new Uri("ws://127.0.0.1:6400/v1/session"),
            DialogRecovery = recovery,
            DialogKey = () => "k",
        };

        var config = new VoiceHandlerConfig { TenantId = "default", GuildId = 1, VoiceChannelId = 2, LinkedUserId = 42 }.WithEngine(options);

        Assert.Equal((VoiceEngineKind.Pipecat, options.DialogUri, recovery), (config.VoiceEngine, config.DialogUri, config.DialogRecovery));
        Assert.Same(options.DialogKey, config.DialogKey);
    }

    private sealed class FakeEmbedder : ISpeakerEmbedder
    {
        public string ModelId => "fake";

        public int EmbeddingDim => 2;

        public ValueTask<float[]> EmbedAsync(ReadOnlyMemory<short> pcm16Mono16k, CancellationToken cancellationToken)
            => ValueTask.FromResult<float[]>([1f, 0f]);
    }
}
