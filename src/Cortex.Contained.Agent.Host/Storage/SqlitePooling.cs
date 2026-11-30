namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Whether the host's own SQLite connections use the Microsoft.Data.Sqlite pool. On by default; the test assembly turns it
/// off so connections close (and release their files) deterministically instead of depending on process-wide pool clears
/// and leak reclamation, which race across tests that run in parallel.
/// </summary>
internal static class SqlitePooling
{
    /// <summary>True to pool connections.</summary>
    internal static bool Enabled { get; set; } = true;
}
