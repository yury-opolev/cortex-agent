using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

/// <summary>Fixed clock and option helpers for state-snapshot tests.</summary>
internal static class StateTestKit
{
    /// <summary>Sunday 29 November 2026, 14:40 in Paris (UTC+01:00).</summary>
    public static readonly DateTimeOffset Now = new(2026, 11, 29, 13, 40, 0, TimeSpan.Zero);

    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static OwnerClock Clock(FakeTimeProvider? time = null) => new(time ?? new FakeTimeProvider(Now), Paris);

    public static StateContext Context(string? channelId = "discord-dm", bool isVoice = false) =>
        new("conv-1", channelId, isVoice, Now, Clock());

    public static IOptionsMonitor<StateSnapshotConfig> Options(StateSnapshotConfig? config = null)
    {
        var monitor = Substitute.For<IOptionsMonitor<StateSnapshotConfig>>();
        monitor.CurrentValue.Returns(config ?? new StateSnapshotConfig());
        return monitor;
    }
}
