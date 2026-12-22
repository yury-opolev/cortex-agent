using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Hosting;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>DI wiring for the dialog sidecar (kept out of Program.cs).</summary>
public static class DialogSidecarRegistration
{
    /// <summary>Registers the compose runner seam and its key, the readiness probe client, the lifecycle and its startup convergence.</summary>
    public static IServiceCollection AddDialogSidecar(this IServiceCollection services, Func<string> key)
    {
        services.AddSingleton(new DialogKeyProvider(key));
        services.AddSingleton<IDialogComposeRunner>(sp => sp.GetRequiredService<DockerComposeCommandRunner>());
        services.AddHttpClient(DialogReadinessProbe.HttpClientName, (sp, c) => c.BaseAddress = HealthAddress(sp.GetService<DiscordChannelOptions>()));
        services.AddSingleton<IDialogReadinessProbe, DialogReadinessProbe>();
        services.AddSingleton<DialogSidecarLifecycle>();
        return services.AddHostedService<DialogSidecarStartup>();
    }

    /// <summary>The Discord options with what only the Bridge can provide: the shared key and, for the compose-managed sidecar, its recovery.</summary>
    public static DiscordChannelOptions Connect(
        DiscordChannelOptions options, DialogSidecarLifecycle lifecycle, Func<string> key, Cortex.Contained.Speech.ISpeechSidecarFaultListener faults)
        => options with
        {
            DialogRecovery = IsComposeManaged(options) ? lifecycle : null,
            DialogKey = key,
            // A restart only helps the speech sidecars compose runs; someone else's dialog has its own.
            SpeechFaults = IsComposeManaged(options) ? faults : null,
        };

    /// <summary>Compose runs the sidecar only behind the default local <c>DialogUri</c>; any other endpoint is someone else's to run.</summary>
    private static bool IsComposeManaged(DiscordChannelOptions? options)
        => options is null || options.DialogUri == DiscordChannelOptions.DefaultDialogUri;

    /// <summary><c>ws://host:port/v1/session</c> → <c>http://host:port/</c> (<c>wss</c> → <c>https</c>).</summary>
    private static Uri HealthAddress(DiscordChannelOptions? options)
    {
        var dialog = options?.DialogUri ?? DiscordChannelOptions.DefaultDialogUri;
        var scheme = dialog.Scheme == Uri.UriSchemeWss ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        return new UriBuilder(scheme, dialog.Host, dialog.Port).Uri;
    }

    /// <summary>Fire-and-forget at startup: runs cortex-dialog only while Discord voice uses the pipecat engine.</summary>
    private sealed class DialogSidecarStartup(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            var options = services.GetService<DiscordChannelOptions>();
            if (!IsComposeManaged(options))
            {
                return Task.CompletedTask;
            }

            var lifecycle = services.GetRequiredService<DialogSidecarLifecycle>();
            var wanted = DialogSidecarLifecycle.IsWanted(options);
            _ = Task.Run(() => lifecycle.ReconcileAsync(wanted, CancellationToken.None), CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}