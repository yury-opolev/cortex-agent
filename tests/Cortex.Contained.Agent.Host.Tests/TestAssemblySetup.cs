using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Tests;

internal static class TestAssemblySetup
{
    [ModuleInitializer]
    internal static void DisableSqlitePooling() => SqlitePooling.Enabled = false;
}
