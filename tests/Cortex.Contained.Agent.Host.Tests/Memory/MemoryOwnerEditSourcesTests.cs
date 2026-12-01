using System.Reflection;
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;
using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

/// <summary>A memory created or edited by the owner in the Bridge records <c>owner-edit:&lt;date&gt;</c>.</summary>
public sealed class MemoryOwnerEditSourcesTests
{
    // Either side of midnight is fine: the call and the check may straddle it.
    private static bool IsOwnerEdit(string reference) =>
        reference == MemorySources.OwnerEdit(DateTimeOffset.UtcNow) || reference == MemorySources.OwnerEdit(DateTimeOffset.UtcNow.AddMinutes(-1));

    [Fact]
    public async Task CreateMemory_FromBridge_RecordsOwnerEdit()
    {
        var management = Substitute.For<IMemoryManagementService>();
        var hub = Hub(management);

        await hub.CreateMemory(new MemoryCreateRequest { Content = "An invented fact" });

        await management.Received(1).CreateAsync(
            "An invented fact", null, null, true, Arg.Is<IReadOnlyList<string>?>(s => s != null && IsOwnerEdit(s.Single())), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateMemory_FromBridge_AddsOwnerEdit()
    {
        var management = Substitute.For<IMemoryManagementService>();
        var hub = Hub(management);

        await hub.UpdateMemory(new MemoryUpdateRequest { MemoryId = "m1", Content = "Edited invented fact" });

        await management.Received(1).UpdateAsync(
            "m1", "Edited invented fact", null, null, Arg.Is<IReadOnlyList<string>?>(s => s != null && IsOwnerEdit(s.Single())), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ManagementUpdateAsync_AddSources_AtomicUnionAfterUpdate()
    {
        var memories = Substitute.For<IMemoryService>();
        memories.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(new MemoryResult { MemoryId = "m1", Content = "x", Sources = ["msg:4"] });
        memories.UpdateAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new MemoryResult { MemoryId = "m1", Content = "y" });
        using var management = new MemoryManagementService(memories, Options.Create(new MemoryMcpOptions()), NullLogger<MemoryManagementService>.Instance);

        await management.UpdateAsync("m1", "y", null, null, ["owner-edit:2026-01-02"], CancellationToken.None);

        Received.InOrder(() =>
        {
            memories.UpdateAsync("m1", "y", null, null, null, Arg.Any<CancellationToken>());
            memories.AddSourcesAsync("m1", Arg.Is<IReadOnlyCollection<string>>(s => s.SequenceEqual(Expected)), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
        });
    }

    private static readonly string[] Expected = ["owner-edit:2026-01-02"];

    private static AgentHub Hub(IMemoryManagementService management)
    {
        var hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        Set(hub, "memoryService", management);
        Set(hub, "logger", NullLogger<AgentHub>.Instance);
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        hub.Context = context;
        return hub;
    }

    private static void Set(AgentHub hub, string field, object value) =>
        typeof(AgentHub).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hub, value);
}
