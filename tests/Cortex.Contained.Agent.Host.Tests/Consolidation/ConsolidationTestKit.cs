using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

/// <summary>Owner zone and wall-clock helpers (30 November 2026 is a Monday; Paris is UTC+01:00 in winter).</summary>
internal static class ConsolidationTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    /// <summary>Paris wall time in November/December 2026 (UTC+01:00).</summary>
    public static DateTimeOffset Local(int day, int hour, int minute = 0, int month = 11) => new(2026, month, day, hour, minute, 0, TimeSpan.FromHours(1));

    /// <summary>An owner clock in Paris over <paramref name="time"/>.</summary>
    public static OwnerClock Clock(TimeProvider time) => new(time, Paris, stampEnabled: false);

    /// <summary>A fake clock at Paris wall time.</summary>
    public static FakeTimeProvider Time(int day, int hour, int minute = 0) => new(Local(day, hour, minute));
}

/// <summary>A real <see cref="MessageStore"/> in a temp directory (unencrypted).</summary>
internal sealed class TempMessageStore : IAsyncDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"consolidation-{Guid.NewGuid():N}");

    public TempMessageStore() =>
        this.Store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);

    public MessageStore Store { get; }

    public async ValueTask DisposeAsync()
    {
        await this.Store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
