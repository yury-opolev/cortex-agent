using System.Reflection;
using Xunit;

namespace Cortex.Contained.TestSupport;

/// <summary>
/// xUnit v2 disposes a test class only through <see cref="IDisposable"/> and <see cref="IAsyncLifetime"/>: an
/// <see cref="IAsyncDisposable.DisposeAsync"/> is never called, so the cleanup it holds (closing stores, deleting temp
/// directories, stopping runtimes) silently never runs.
/// </summary>
public static class XunitDisposalGuard
{
    /// <summary>
    /// Full names of the test classes of <paramref name="assembly"/> (a public instance method carries
    /// <see cref="FactAttribute"/> or <see cref="TheoryAttribute"/>) that implement <see cref="IAsyncDisposable"/>
    /// without <see cref="IAsyncLifetime"/>, sorted.
    /// </summary>
    public static IReadOnlyList<string> UndisposedTestClasses(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return
        [
            .. assembly.GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false }
                    && typeof(IAsyncDisposable).IsAssignableFrom(type)
                    && !typeof(IAsyncLifetime).IsAssignableFrom(type)
                    && type.GetMethods(BindingFlags.Public | BindingFlags.Instance).Any(method => method.IsDefined(typeof(FactAttribute), inherit: true)))
                .Select(type => type.FullName ?? type.Name)
                .Order(StringComparer.Ordinal),
        ];
    }
}
