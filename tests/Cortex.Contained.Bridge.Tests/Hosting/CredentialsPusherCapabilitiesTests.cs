using Cortex.Contained.Bridge.Hosting;
using Cortex.Contained.Bridge.RemoteServices;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Hosting;

public sealed class CredentialsPusherCapabilitiesTests
{
    private static CredentialsPusher Pusher() => new(
        tenantRouter: null!,
        config: new BridgeConfig(),
        httpClientFactory: null!,
        secretManager: null!,
        modelCatalog: null!,
        resolver: new RemoteServiceResolver(),
        tokenRefreshService: null!,
        logger: NullLogger<CredentialsPusher>.Instance);

    [Fact]
    public async Task PushCapabilities_EveryTenantGetsDeliveryReports_FailuresIsolated()
    {
        var ok = new FakeTarget("default");
        var failing = new FakeTarget("old-agent") { Throw = true };
        var ok2 = new FakeTarget("t2");

        await Pusher().PushBridgeCapabilitiesToTargetsAsync(CredentialsPusher.Capabilities, [ok, failing, ok2], CancellationToken.None);

        Assert.True(ok.Received!.SupportsDeliveryReports);
        Assert.True(ok2.Received!.SupportsDeliveryReports);
    }

    private sealed class FakeTarget(string tenantId) : IBridgeCapabilitiesPushTarget
    {
        public string TenantId { get; } = tenantId;

        public bool Throw { get; init; }

        public BridgeCapabilities? Received { get; private set; }

        public Task ProvideBridgeCapabilitiesAsync(BridgeCapabilities capabilities, CancellationToken cancellationToken)
        {
            this.Received = capabilities;
            return this.Throw ? throw new InvalidOperationException("method not found on an older agent") : Task.CompletedTask;
        }
    }
}
