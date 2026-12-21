using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Hosting;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>DI wiring for the dialog sidecar (kept out of Program.cs).</summary>
public static class DialogSidecarRegistration
{
    /// <summary>Registers the compose runner seam, the readiness probe client, the lifecycle and its startup convergence.</summary>
    public static IServiceCollection AddDialogSidecar(this IServiceCollection services)
    {
        services.AddSingleton<IDialogComposeRunner>(sp => sp.GetRequiredService<DockerComposeCommandRunner>());
        services.AddHttpClient(DialogReadinessProbe.HttpClientName, c => c.BaseAddress = new Uri("http://127.0.0.1:5400"));
        services.AddSingleton<IDialogReadinessProbe, DialogReadinessProbe>();
        services.AddSingleton<DialogSidecarLifecycle>();
        return services.AddHostedService<DialogSidecarStartup>();
    }

    /// <summary>Fire-and-forget at startup: runs cortex-dialog only while Discord voice uses the pipecat engine.</summary>
    private sealed class DialogSidecarStartup(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            var lifecycle = services.GetRequiredService<DialogSidecarLifecycle>();
            var wanted = DialogSidecarLifecycle.IsWanted(services.GetService<DiscordChannelOptions>());
            _ = Task.Run(() => lifecycle.ReconcileAsync(wanted, CancellationToken.None), CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}