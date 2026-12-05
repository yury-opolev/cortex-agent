using System.Runtime.CompilerServices;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

/// <summary>An <see cref="ILlmClient"/> whose answers a test scripts; records every request.</summary>
internal sealed class ScriptedLlm : ILlmClient
{
    private readonly Lock sync = new();

    public Func<LlmCompletionRequest, LlmCompletionResult> Complete { get; set; } =
        _ => new LlmCompletionResult { Success = true, Content = "{}", Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 5 } };

    public Func<LlmCompletionRequest, IReadOnlyList<LlmStreamChunk>> Stream { get; set; } =
        _ => [new LlmStreamChunk { ContentDelta = "ok" }, new LlmStreamChunk { IsComplete = true, Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 5 } }];

    /// <summary>Runs before each streamed chunk is yielded (tests advance a fake clock here).</summary>
    public Action? BeforeChunk { get; set; }

    public List<LlmCompletionRequest> Requests { get; } = [];

    public List<LlmCompletionRequest> Streamed { get; } = [];

    public Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken cancellationToken)
    {
        lock (this.sync)
        {
            this.Requests.Add(request);
        }

        return Task.FromResult(this.Complete(request));
    }

    public async IAsyncEnumerable<LlmStreamChunk> StreamCompleteAsync(LlmCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        lock (this.sync)
        {
            this.Streamed.Add(request);
        }

        foreach (var chunk in this.Stream(request))
        {
            this.BeforeChunk?.Invoke();
            await Task.Yield();
            yield return chunk;
        }
    }
}
