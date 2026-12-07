using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>Where the memory_index step reads memory titles from.</summary>
public interface IMemoryIndexSource
{
    /// <summary>Every non-quarantined memory's id and title, sorted by id (ordinal).</summary>
    Task<IReadOnlyList<MemoryIndexTitle>> ListTitlesAsync(CancellationToken cancellationToken);
}

/// <summary><see cref="IMemoryIndexSource"/> over the memory management listing (read-only), quarantined memories excluded (D10 of the history locator).</summary>
public sealed class MemoryIndexSource : IMemoryIndexSource
{
    private const int PageSize = 50;
    private readonly IMemoryManagementService management;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined;

    /// <summary>Creates the source.</summary>
    public MemoryIndexSource(IMemoryManagementService management, Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined)
    {
        this.management = management;
        this.quarantined = quarantined;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemoryIndexTitle>> ListTitlesAsync(CancellationToken cancellationToken)
    {
        var hidden = await this.quarantined(cancellationToken).ConfigureAwait(false);
        var byId = new Dictionary<string, MemoryIndexTitle>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            var page = await this.management.ListAsync(PageSize, offset, cancellationToken).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            foreach (var item in page.Items)
            {
                if (!hidden.Contains(item.MemoryId))
                {
                    byId.TryAdd(item.MemoryId, new MemoryIndexTitle(item.MemoryId, MemoryIndexTitles.For(item.Title, item.Content)));
                }
            }

            offset += page.Items.Count;
            if (offset >= page.TotalCount)
            {
                break;
            }
        }

        return [.. byId.Values.OrderBy(t => t.MemoryId, StringComparer.Ordinal)];
    }
}
