using System.Text.Json;
using Cortex.Contained.Agent.Host.Llm.Providers;
using Cortex.Contained.Agent.Host.Llm.Providers.Anthropic;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class AnthropicHistoryBreakpointTests
{
    private static LlmMessage Tail() => new() { Role = "user", Content = "<state_snapshot/>", MessageType = LlmMessageType.StateTail };

    [Fact]
    public void BuildAnthropicMessages_TailAfterUserMessage_MarksTheBlockBeforeTheTail()
    {
        List<LlmMessage> messages =
        [
            new() { Role = "system", Content = "sys" },
            new() { Role = "user", Content = "hi" },
            new() { Role = "assistant", Content = "hello" },
            new() { Role = "user", Content = "q" },
            Tail(),
        ];

        var (_, result) = AnthropicApiClient.BuildAnthropicMessages(messages);

        var last = result[^1];
        Assert.Equal("user", last.Role);
        Assert.Equal(2, last.Content.Count);
        Assert.Equal("q", last.Content[0].Text);
        Assert.NotNull(last.Content[0].CacheControl);
        Assert.Null(last.Content[1].CacheControl);
        Assert.All(result.Take(result.Count - 1).SelectMany(m => m.Content), b => Assert.Null(b.CacheControl));
    }

    [Fact]
    public void BuildAnthropicMessages_TailAfterToolResult_MarksTheToolResult()
    {
        List<LlmMessage> messages =
        [
            new() { Role = "system", Content = "sys" },
            new() { Role = "user", Content = "go" },
            new() { Role = "assistant", ToolCalls = [new LlmToolCall { Id = "c1", Name = "t", Arguments = "{}" }] },
            new() { Role = "tool", ToolCallId = "c1", Content = "r" },
            Tail(),
        ];

        var (_, result) = AnthropicApiClient.BuildAnthropicMessages(messages);

        var last = result[^1].Content;
        Assert.Equal("tool_result", last[0].Type);
        Assert.NotNull(last[0].CacheControl);
        Assert.Equal("text", last[1].Type);
        Assert.Null(last[1].CacheControl);
    }

    [Fact]
    public void BuildAnthropicMessages_NoTail_SetsNoHistoryBreakpoint()
    {
        List<LlmMessage> messages = [new() { Role = "system", Content = "sys" }, new() { Role = "user", Content = "q" }];

        var (_, result) = AnthropicApiClient.BuildAnthropicMessages(messages);

        Assert.All(result.SelectMany(m => m.Content), b => Assert.Null(b.CacheControl));
    }

    [Fact]
    public void BuildAnthropicMessages_Breakpoint_SerializesAsEphemeralCacheControl()
    {
        List<LlmMessage> messages = [new() { Role = "user", Content = "q" }, Tail()];

        var (_, result) = AnthropicApiClient.BuildAnthropicMessages(messages);

        var json = JsonSerializer.Serialize(result, ProviderClientHelpers.JsonOptions);
        Assert.Contains("\"cache_control\":{\"type\":\"ephemeral\"}", json, StringComparison.Ordinal);
    }
}
