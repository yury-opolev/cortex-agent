using System.Text.Json;

namespace Cortex.CodeQuality;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(QualityOptions.Parse(args)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
            or JsonException or InvalidOperationException or FormatException)
        {
            Console.Error.WriteLine($"Source quality failed: {ex.Message}");
            return 2;
        }
    }

    private static async Task<int> RunAsync(QualityOptions options)
    {
        var items = SourceFiles.Measure(options.Root, options.Project);
        var findings = QualityPolicy.Findings(items);
        var path = BaselineFile.PathFor(options.Root);
        var actual = BaselineFile.FromFindings(findings);
        if (options.Command == "create-baseline")
        {
            if (File.Exists(path))
            {
                throw new InvalidOperationException("Baseline already exists. Use ratchet; allowances may only decrease.");
            }

            BaselineFile.Write(path, actual);
        }

        var baseline = BaselineFile.Read(path);
        var errors = SnapshotErrors(options, findings, baseline, actual);
        errors.AddRange(await BaselineGuard.CheckAsync(options, baseline, findings).ConfigureAwait(false));
        if (options.Command == "ratchet" && errors.Count == 0)
        {
            BaselineFile.Write(path, actual);
        }

        if (options.Report is not null)
        {
            WriteReport(options.Report, items, findings);
        }

        Console.WriteLine($"Source quality: {items.Count} symbols, {findings.Count} legacy/current violations, {errors.Count} errors.");
        foreach (var error in errors)
        {
            Console.Error.WriteLine(error);
        }

        if (options.Command == "report")
        {
            foreach (var finding in findings.OrderByDescending(f => (double)f.Value / f.Limit).Take(20))
            {
                Console.WriteLine($"{finding.File}:{finding.Line} {finding.Metric}={finding.Value}/{finding.Limit} {finding.Symbol}");
            }
        }

        return errors.Count == 0 ? 0 : 1;
    }

    private static List<string> SnapshotErrors(
        QualityOptions options, IReadOnlyList<Finding> findings,
        IReadOnlyDictionary<string, int> baseline, IReadOnlyDictionary<string, int> actual)
    {
        var errors = QualityBaseline.Check(findings, baseline).ToList();
        if (options.Command is "check" or "report")
        {
            var relevant = BaselineFile.ForProject(baseline, options);
            errors.AddRange(QualityBaseline.CheckAllowances(relevant, actual)
                .Select(error => $"Stale baseline; run ratchet: {error}"));
        }

        return errors;
    }

    private static void WriteReport(string path, IReadOnlyList<MetricItem> items, IReadOnlyList<Finding> findings)
    {
        var report = new { Symbols = items, Findings = findings };
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(report, BaselineFile.JsonOptions) + "\n");
    }
}
