using System.Reflection;
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Hubs;

public sealed class AgentHubDeliveryTests
{
    private readonly BridgeClientAccessor accessor = new(Substitute.For<IHubContext<AgentHub, IAgentHubClient>>());
    private readonly IDeliveryReportSink sink = Substitute.For<IDeliveryReportSink>();

    private AgentHub CreateHub()
    {
        // The handlers are thin delegates; exercise them without the full hub ctor (as AgentHubMcpTests does).
        var hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        Set(hub, "bridgeClientAccessor", this.accessor);
        Set(hub, "deliveryReportSink", this.sink);
        Set(hub, "logger", NullLogger<AgentHub>.Instance);
        return hub;
    }

    private static void Set(object target, string field, object value)
    {
        var info = typeof(AgentHub).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(info);
        info!.SetValue(target, value);
    }

    [Fact]
    public async Task ReportDelivery_ForwardsToSink()
    {
        await this.CreateHub().ReportDelivery(new DeliveryReportMessage { OutboxId = "ob_1", Ok = false, ErrorKind = DeliveryErrorKind.NotFound });

        await this.sink.Received(1).ApplyReportAsync("ob_1", false, DeliveryErrorKind.NotFound, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProvideBridgeCapabilities_SetOnAccessor_ResetByNextConnection()
    {
        this.accessor.SetConnectionId("c1");

        await this.CreateHub().ProvideBridgeCapabilities(new BridgeCapabilities { SupportsDeliveryReports = true });
        Assert.True(this.accessor.SupportsDeliveryReports);

        this.accessor.SetConnectionId("c2");
        Assert.False(this.accessor.SupportsDeliveryReports);
    }
}
