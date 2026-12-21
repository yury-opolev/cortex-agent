using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class VoiceTurnTelemetryTests
{
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly ListLogger logger = new();

    private static UserTurnMessage Turn(string id) => new() { TurnId = id, Text = "Log a set.", EosToTurnMs = 400, SttMs = 250 };

    [Fact]
    public void ACompletedTurn_LogsEveryStageFromTheEndOfSpeech()
    {
        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
        telemetry.Begin(Turn("t1"));
        this.time.Advance(TimeSpan.FromMilliseconds(20));
        telemetry.Dispatched();
        this.time.Advance(TimeSpan.FromMilliseconds(1180));
        telemetry.FirstText();
        telemetry.ToolRound();
        this.time.Advance(TimeSpan.FromMilliseconds(300));
        telemetry.FirstAudio();
        telemetry.FirstAudio();

        telemetry.Complete(interrupted: false);

        Assert.Equal(
            "[voice-turn] turn=t1 engine=pipecat eosToTurnMs=400 sttMs=250 dispatchMs=420 agentFirstTextMs=1600 firstAudioMs=1900 toolRound=true interrupted=false",
            Assert.Single(this.logger.Lines));
    }

    [Fact]
    public void ANewTurn_LogsTheUnfinishedOneFirst_AndATurnIsLoggedOnce()
    {
        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
        telemetry.Begin(Turn("t1"));
        telemetry.Begin(Turn("t2"));
        telemetry.Complete(interrupted: true);
        telemetry.Complete(interrupted: false);

        Assert.Equal(2, this.logger.Lines.Count);
        Assert.Contains("turn=t1", this.logger.Lines[0], StringComparison.Ordinal);
        Assert.Contains("dispatchMs=-1", this.logger.Lines[0], StringComparison.Ordinal);
        Assert.EndsWith("turn=t2 engine=pipecat eosToTurnMs=400 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false interrupted=true", this.logger.Lines[1], StringComparison.Ordinal);
    }
}

/// <summary>Captures formatted log lines.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly List<string> lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (this.lines)
            {
                return [.. this.lines];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (this.lines)
        {
            this.lines.Add(formatter(state, exception));
        }
    }
}
