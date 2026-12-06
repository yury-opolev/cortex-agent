using Cortex.Contained.Agent.Host.Llm;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class DirectLlmClientLimitsTests
{
    [Fact]
    public void LimitsFor_ModelWithPushedMetadata_ReturnsItsWindowAndOutput_OtherwiseNull()
    {
        var client = new DirectLlmClient(Substitute.For<IHttpClientFactory>(), NullLogger<DirectLlmClient>.Instance);
        client.ConfigureCredentials(new LlmCredentials
        {
            Providers =
            [
                new LlmProviderCredential
                {
                    Name = "anthropic",
                    Api = "openai-completions",
                    BaseUrl = "https://example.invalid",
                    Kind = CredentialKind.ApiKey,
                    ApiKey = "k",
                    Models = ["claude-opus-5.5", "claude-sonnet-5.5"],
                    ModelMetadata = [new LlmModelMetadata { Id = "claude-sonnet-5.5", ContextWindow = 1_000_000, MaxOutputTokens = 64_000 }],
                },
            ],
        });

        Assert.Equal((1_000_000, 64_000), client.LimitsFor("claude-sonnet-5.5"));
        Assert.Null(client.LimitsFor("claude-opus-5.5"));
        Assert.Null(client.LimitsFor("unknown"));
    }
}
