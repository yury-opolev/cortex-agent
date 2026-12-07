using Microsoft.Data.Sqlite;

namespace Cortex.Contained.TestSupport;

/// <summary>
/// A uniquely named directory under the system temp folder (<c>&lt;prefix&gt;-&lt;32 hex&gt;</c>), deleted with everything in
/// it on <see cref="Dispose"/>. <see cref="Delete"/> retries while files are still held: after the first failure it
/// clears the SQLite connection pools (a disposed pooled connection keeps its file open), then waits 50, 100, 200, 400
/// and 800 ms between tries. A directory that still cannot be deleted is left behind instead of failing the test.
/// </summary>
public sealed class TempDirectory : IDisposable
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(800),
    ];

    /// <summary>Creates <c>%TEMP%/&lt;prefix&gt;-&lt;guid&gt;</c>.</summary>
    /// <param name="prefix">Names the owner, e.g. <c>outbox</c>; shows up in leak reports.</param>
    public TempDirectory(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        this.Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")).FullName;
    }

    /// <summary>Full path of the directory; it exists until <see cref="Dispose"/>.</summary>
    public string Path { get; }

    /// <summary>A path inside the directory (not created).</summary>
    public string Combine(params string[] parts) => System.IO.Path.Combine([this.Path, .. parts]);

    /// <summary>Creates a new uniquely named subdirectory and returns its full path.</summary>
    public string NewSubdirectory() => Directory.CreateDirectory(this.Combine(Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Deletes the directory (see <see cref="Delete"/>).</summary>
    public void Dispose() => Delete(this.Path);

    /// <summary>Deletes <paramref name="path"/> and everything in it, retrying as the class describes; true when it is gone.</summary>
    public static bool Delete(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == RetryDelays.Length)
                {
                    return false;
                }

                if (attempt == 0)
                {
                    SqliteConnection.ClearAllPools();
                }

                Thread.Sleep(RetryDelays[attempt]);
            }
        }
    }
}
