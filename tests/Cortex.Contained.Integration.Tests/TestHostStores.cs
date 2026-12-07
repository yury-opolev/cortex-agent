using Cortex.Contained.Agent.Host.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace Cortex.Contained.Integration.Tests;

/// <summary>
/// Single-connection stores that Program registers as ready-made instances (<c>AddSingleton(new …)</c>, e.g. the
/// maintenance store): the container never disposes those, so their database files stay open after a test host
/// stops and its directory cannot be deleted. A factory collects them from every host it builds and disposes them
/// once the hosts have stopped.
/// </summary>
internal sealed class TestHostStores
{
    private readonly List<SqliteStoreBase> stores = [];
    private readonly Lock sync = new();

    /// <summary>Remembers the ready-made stores of the host <paramref name="builder"/> builds.</summary>
    public void CollectFrom(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            lock (this.sync)
            {
                this.stores.AddRange(services.Where(d => !d.IsKeyedService).Select(d => d.ImplementationInstance).OfType<SqliteStoreBase>());
            }
        });

    /// <summary>Disposes every collected store (call after the hosts stopped).</summary>
    public void DisposeAll()
    {
        lock (this.sync)
        {
            foreach (var store in this.stores)
            {
                store.Dispose();
            }

            this.stores.Clear();
        }
    }
}
