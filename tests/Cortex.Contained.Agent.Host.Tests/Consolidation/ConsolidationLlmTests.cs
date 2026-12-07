using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationLlmTests : IDisposable
{
    private readonly ScriptedLlm llm = new();
    private readonly FakeActivity activity = new();
    private readonly IModelProvider models = Substitute.For<IModelProvider>();
    private readonly ConsolidationOptions options = new();

    public ConsolidationLlmTests() => this.models.MemoryModel.Returns("memory-model");

    public void Dispose() => this.activity.Dispose();

    private ConsolidationLlm Llm() => new(this.llm, this.models, () => this.options, NullLogger<ConsolidationLlm>.Instance);

    private StepContext Context() => new(
        1,
        new DateOnly(2026, 11, 29),
        null,
        LlmBudget.For(this.options),
        this.activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    private Task<ConsolidationLlmResult> CallAsync(StepContext? context = null) =>
        this.Llm().CompleteAsync(ConsolidationSteps.Hygiene, "SYSTEM", "USER", context ?? this.Context(), CancellationToken.None);

    [Fact]
    public async Task Ok_UsesTheMemoryModelAtTemperatureZero()
    {
        this.llm.Answer((_, _) => "{}");

        var result = await this.CallAsync();

        Assert.True(result.IsOk);
        Assert.Equal("{}", result.Content);
        var request = Assert.Single(this.llm.Requests);
        Assert.Equal("memory-model", request.Model);
        Assert.Equal(0.0, request.Temperature);
        Assert.Equal("SYSTEM", request.Messages[0].Content);
        Assert.Equal("USER", request.Messages[1].Content);
    }

    [Fact]
    public async Task ConfiguredModel_Wins()
    {
        this.options.Model = "night-model";
        this.llm.Answer((_, _) => "{}");

        await this.CallAsync();

        Assert.Equal("night-model", Assert.Single(this.llm.Requests).Model);
    }

    [Fact]
    public async Task Busy_MakesNoCall()
    {
        this.activity.Reason = BusyReason.RecentOwnerMessage;

        var result = await this.CallAsync();

        Assert.Equal(ConsolidationLlmStatus.Busy, result.Status);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task NoBudget_MakesNoCall()
    {
        this.options.StepCaps.Hygiene = 0;

        var result = await this.CallAsync();

        Assert.Equal(ConsolidationLlmStatus.BudgetExhausted, result.Status);
        Assert.Equal(StepStatus.BudgetExhausted, result.StopStatus);
        Assert.Empty(this.llm.Requests);
    }

    [Fact]
    public async Task ProviderFailure_IsFailed()
    {
        this.llm.Answer((_, _) => null);

        Assert.Equal(ConsolidationLlmStatus.Failed, (await this.CallAsync()).Status);
    }

    [Fact]
    public async Task MessageArrivingDuringTheCall_InterruptsIt()
    {
        this.llm.Handler = async (_, ct) =>
        {
            this.activity.Interrupt();
            await Task.Delay(Timeout.Infinite, ct);
            return new LlmCompletionResult { Success = true, Content = "late" };
        };

        var result = await this.CallAsync();

        Assert.Equal(ConsolidationLlmStatus.Interrupted, result.Status);
        Assert.Equal(StepStatus.Paused, result.StopStatus);
        Assert.Null(result.Content);
    }

    [Fact]
    public async Task Ok_ReturnsTheFinishReason()
    {
        this.llm.Handler = (_, _) => Task.FromResult(new LlmCompletionResult { Success = true, Content = "- Health: gym", FinishReason = "length" });

        var result = await this.CallAsync();

        Assert.True(result.IsOk);
        Assert.Equal("length", result.FinishReason);
    }

    [Fact]
    public async Task DefaultOverload_KeepsTheMediumOutputLimit_Unclamped()
    {
        this.llm.Answer((_, _) => "{}");

        await this.CallAsync();

        var request = Assert.Single(this.llm.Requests);
        Assert.Equal(TokenLimits.Medium, request.MaxTokens);
        Assert.False(request.ClampMaxTokensToModel);
    }

    [Fact]
    public async Task MaxTokensOverload_AsksForMore_ClampedToTheModel()
    {
        this.llm.Answer((_, _) => "{}");

        await this.Llm().CompleteAsync(ConsolidationSteps.Hygiene, "SYSTEM", "USER", this.Context(), 8_192, CancellationToken.None);

        var request = Assert.Single(this.llm.Requests);
        Assert.Equal(8_192, request.MaxTokens);
        Assert.True(request.ClampMaxTokensToModel);
    }
}
