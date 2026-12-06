using Cortex.Contained.Agent.Host.Llm;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class DirectLlmClientMaxTokensClampTests
{
    private static ProviderState Provider() => new(new LlmProviderCredential
    {
        Name = "p",
        Api = "anthropic-messages",
        Models = ["small", "other"],
        ModelMetadata = [new LlmModelMetadata { Id = "small", MaxOutputTokens = 8_192 }],
    });

    private static LlmCompletionRequest Request(string model, int maxTokens, bool clamp = true) => new()
    {
        Model = model,
        RequestId = "r",
        ConversationId = "c",
        Messages = [],
        MaxTokens = maxTokens,
        ClampMaxTokensToModel = clamp,
    };

    [Fact]
    public void ClampMaxTokens_KnownModelBelowTheRequest_ClampsToTheModelLimit()
    {
        Assert.Equal(8_192, DirectLlmClient.ClampMaxTokens(Provider(), Request("small", 16_384)).MaxTokens);
    }

    [Theory]
    [InlineData("small", 4_096, true)]
    [InlineData("other", 16_384, true)]
    [InlineData("small", 16_384, false)]
    public void ClampMaxTokens_UnknownModelLowerRequestOrNotOptedIn_IsUnchanged(string model, int maxTokens, bool clamp)
    {
        Assert.Equal(maxTokens, DirectLlmClient.ClampMaxTokens(Provider(), Request(model, maxTokens, clamp)).MaxTokens);
    }
}
