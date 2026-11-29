using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Tests.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboundPolicyTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private ChannelCircuitBreaker Breaker(int threshold = 5) =>
        new(() => new OutboxBreakerOptions { FailureThreshold = threshold, OpenSeconds = 120, MaxOpenSeconds = 1800 }, this.h.Time);

    private OutboundPolicy Policy(OutboxOptions? options = null) =>
        new(this.h.Store, this.Breaker(), () => options ?? new OutboxOptions(), this.h.Time);

    private OutboxRow Candidate(string text = "ping", string scope = "conversation", string? runId = null) =>
        MessageStoreOutboxTests.Row("new", OutboundKind.Proactive, "discord-dm", OutboxState.Pending, this.h.Time.GetUtcNow(), runId, OutboundContent.Hash("discord-dm", text), scope);

    private async Task SeedAsync(string key, string text = "ping", string scope = "conversation", string? runId = null, OutboxState state = OutboxState.Delivered, string channel = "discord-dm") =>
        await this.h.Store.InsertOutboxAsync(MessageStoreOutboxTests.Row(key, OutboundKind.Proactive, channel, state, this.h.Time.GetUtcNow(), runId, OutboundContent.Hash(channel, text), scope), null, CancellationToken.None);

    [Fact]
    public void Hash_NormalizesWhitespaceAndCase_ButNotChannel()
    {
        Assert.Equal(OutboundContent.Hash("c", "Hello   World "), OutboundContent.Hash("c", "hello world"));
        Assert.NotEqual(OutboundContent.Hash("c", "hello"), OutboundContent.Hash("d", "hello"));
    }

    [Fact]
    public void ScopeFor_TimerAndScheduledRunsGetFiringScope()
    {
        Assert.Equal("firing:run_t", OutboundContent.ScopeFor(new RunProvenance("run_t", AuthorKinds.Timer, null, "c", null)));
        Assert.Equal("firing:run_s", OutboundContent.ScopeFor(new RunProvenance("run_s", AuthorKinds.ScheduledTask, "t", "c", null)));
        Assert.Equal(OutboundContent.ConversationScope, OutboundContent.ScopeFor(new RunProvenance("run_m", AuthorKinds.Main, null, "c", null)));
        Assert.Equal(OutboundContent.ConversationScope, OutboundContent.ScopeFor(null));
    }

    [Fact]
    public async Task Evaluate_DuplicateInWindow_RejectedAsDedup_OutsideWindowAllowed()
    {
        await this.SeedAsync("old");

        var verdict = await this.Policy().EvaluateAsync(this.Candidate(), CancellationToken.None);
        Assert.Equal(SuppressReasons.Dedup, verdict.Reason);
        Assert.StartsWith("Duplicate of a message sent", verdict.Message, StringComparison.Ordinal);

        this.h.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.True((await this.Policy().EvaluateAsync(this.Candidate(), CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task Evaluate_FiringScope_AllowsRepeatedCueAcrossFirings()
    {
        await this.SeedAsync("cue1", "rest over", "firing:run_1");

        Assert.True((await this.Policy().EvaluateAsync(this.Candidate("rest over", "firing:run_2"), CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task Evaluate_PerRunCap()
    {
        for (var i = 0; i < 3; i++)
        {
            await this.SeedAsync($"r{i}", $"text {i}", runId: "run_a");
        }

        var verdict = await this.Policy().EvaluateAsync(this.Candidate("fresh", runId: "run_a"), CancellationToken.None);
        Assert.Equal(SuppressReasons.Rate, verdict.Reason);
        Assert.Contains("per run", verdict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Evaluate_PerChannelAndGlobalHourlyCaps()
    {
        var options = new OutboxOptions { ProactivePerRun = 100, ProactivePerChannelPerHour = 2, ProactiveGlobalPerHour = 3 };
        await this.SeedAsync("a", "a");
        await this.SeedAsync("b", "b");

        Assert.Contains("to discord-dm", (await this.Policy(options).EvaluateAsync(this.Candidate("c"), CancellationToken.None)).Message, StringComparison.Ordinal);

        await this.SeedAsync("v", "v", channel: "voice-default");
        var other = this.Candidate("d") with { ChannelId = "webchat-default", ContentHash = OutboundContent.Hash("webchat-default", "d") };
        Assert.Contains("per hour; not sent", (await this.Policy(options).EvaluateAsync(other, CancellationToken.None)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Breaker_OpensAtThreshold_HalfOpenAllowsOneProbe_FailedProbeDoublesCooldown()
    {
        var breaker = this.Breaker(threshold: 5);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(breaker.TryAcquire("d").Allowed);
            breaker.RecordFailure("d");
        }

        var blocked = breaker.TryAcquire("d");
        Assert.False(blocked.Allowed);
        Assert.Equal(this.h.Time.GetUtcNow().AddSeconds(120), blocked.OpenUntil);

        this.h.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.True(breaker.TryAcquire("d").Allowed);
        Assert.False(breaker.TryAcquire("d").Allowed);
        breaker.RecordFailure("d");
        Assert.Equal(this.h.Time.GetUtcNow().AddSeconds(240), breaker.TryAcquire("d").OpenUntil);

        this.h.Time.Advance(TimeSpan.FromSeconds(240));
        Assert.True(breaker.TryAcquire("d").Allowed);
        breaker.RecordSuccess("d");
        Assert.True(breaker.TryAcquire("d").Allowed);
        Assert.True(breaker.TryAcquire("d").Allowed);
    }

    [Fact]
    public void Breaker_NeutralOutcomeReleasesProbe()
    {
        var breaker = this.Breaker(threshold: 1);
        breaker.RecordFailure("d");
        this.h.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.True(breaker.TryAcquire("d").Allowed);

        breaker.RecordNeutral("d");

        Assert.True(breaker.TryAcquire("d").Allowed);
    }
}
