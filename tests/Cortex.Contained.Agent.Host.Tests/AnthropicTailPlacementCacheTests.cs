using System.Text.Json;
using Cortex.Contained.Agent.Host.Llm.Providers;
using Cortex.Contained.Agent.Host.Llm.Providers.Anthropic;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class AnthropicTailPlacementCacheTests
{
    private static LlmMessage Tail() => new() { Role = "user", Content = "<working_memory/>\n<state_snapshot/>", MessageType = LlmMessageType.StateTail };

    [Fact]
    public void BuildAnthropicMessages_TailBeforeTheOwnersLatestMessage_MarksTheBlockBeforeTheTail()
    {
        List<LlmMessage> messages =
        [
            new() { Role = "system", Content = "sys" },
            new() { Role = "user", Content = "hi" },
            new() { Role = "assistant", Content = "hello" },
            Tail(),
            new() { Role = "user", Content = "q" },
        ];

        var (_, result) = AnthropicApiClient.BuildAnthropicMessages(messages);

        Assert.Equal(3, result.Count);
        Assert.NotNull(result[1].Content[0].CacheControl);
        Assert.Equal("hello", result[1].Content[0].Text);
        Assert.Equal(["<working_memory/>\n<state_snapshot/>", "q"], result[2].Content.Select(b => b.Text));
        Assert.All(result[2].Content, b => Assert.Null(b.CacheControl));
        Assert.Null(result[0].Content[0].CacheControl);
    }

    [Fact]
    public void BuildAnthropicMessages_OneHourTtl_SerializesTtlOnTheHistoryBreakpoint()
    {
        List<LlmMessage> messages = [new() { Role = "user", Content = "q" }, Tail()];

        var (_, result) = AnthropicApiClient.BuildAnthropicMessages(messages, LlmCompletionRequest.OneHourCacheTtl);

        var json = JsonSerializer.Serialize(result, ProviderClientHelpers.JsonOptions);
        Assert.Contains("\"cache_control\":{\"type\":\"ephemeral\",\"ttl\":\"1h\"}", json, StringComparison.Ordinal);
    }

    [Fact]
    public void SystemAndToolBreakpoints_CarryTheTtl()
    {
        var system = AnthropicApiClient.BuildAnthropicSystemBlocks("sys", "1h")!;
        var tools = AnthropicApiClient.BuildAnthropicTools(
            [new LlmToolDefinition { Name = "a", Description = "d", ParametersSchema = "{}" }, new LlmToolDefinition { Name = "b", Description = "d", ParametersSchema = "{}" }],
            "1h");

        Assert.Equal("1h", system[0].CacheControl!.Ttl);
        Assert.Null(tools[0].CacheControl);
        Assert.Equal("1h", tools[1].CacheControl!.Ttl);
    }

    [Theory]
    [InlineData(null, "1h", "1h")]
    [InlineData("anthropic-messages", "1h", "1h")]
    [InlineData("github-copilot-api", "1h", null)]
    [InlineData(null, "2h", null)]
    [InlineData(null, null, null)]
    public void EffectiveCacheTtl_OnlyOneHour_AndNeverForCopilot(string? api, string? requested, string? expected)
    {
        Assert.Equal(expected, AnthropicApiClient.EffectiveCacheTtl(api, requested));
    }

    [Fact]
    public void Betas_WithCacheTtl_AddTheExtendedTtlBeta()
    {
        Assert.Equal("a,extended-cache-ttl-2025-04-11", AnthropicApiClient.WithBetas("a", effort: null, cacheTtl: "1h"));
        Assert.Equal("a", AnthropicApiClient.WithBetas("a", effort: null, cacheTtl: null));
    }
}
