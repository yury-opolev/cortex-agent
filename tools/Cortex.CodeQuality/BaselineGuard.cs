using System.Diagnostics;

namespace Cortex.CodeQuality;

internal static class BaselineGuard
{
    public static async Task<IReadOnlyList<string>> CheckAsync(
        QualityOptions options, IReadOnlyDictionary<string, int> current, IReadOnlyList<Finding> findings)
    {
        if (options.Base is null)
        {
            return [];
        }

        await GitAsync(options.Root, ["rev-parse", "--verify", $"{options.Base}^{{commit}}"]).ConfigureAwait(false);
        var files = await GitAsync(options.Root, ["ls-tree", "--name-only", options.Base, "--", "quality/baseline.json"])
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(files))
        {
            var actual = BaselineFile.FromFindings(findings);
            return QualityBaseline.CheckAllowances(current, actual);
        }

        var json = await GitAsync(options.Root, ["show", $"{options.Base}:quality/baseline.json"]).ConfigureAwait(false);
        return QualityBaseline.CheckAllowances(current, BaselineFile.Parse(json));
    }

    private static async Task<string> GitAsync(string root, string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new IOException("Unable to start git.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new IOException($"git {arguments[0]} failed: {await error.ConfigureAwait(false)}");
        }

        return await output.ConfigureAwait(false);
    }
}
