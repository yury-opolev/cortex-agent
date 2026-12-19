using System.Text.Json;

namespace Cortex.CodeQuality;

internal static class BaselineFile
{
    internal static JsonSerializerOptions JsonOptions { get; } = new() { WriteIndented = true };

    public static string PathFor(string root) => Path.Combine(root, "quality", "baseline.json");

    public static SortedDictionary<string, int> Read(string path) => Parse(File.ReadAllText(path));

    public static SortedDictionary<string, int> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            var value = entry.Value.GetInt32();
            if (value <= 0 || !result.TryAdd(entry.Name, value))
            {
                throw new InvalidDataException($"Invalid or duplicate baseline entry: {entry.Name}");
            }
        }

        return result;
    }

    public static SortedDictionary<string, int> FromFindings(IEnumerable<Finding> findings)
        => new(findings.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal), StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, int> ForProject(
        IReadOnlyDictionary<string, int> baseline, QualityOptions options)
    {
        if (options.Project is null)
        {
            return baseline;
        }

        var prefix = SourceFiles.Relative(options.Root, options.Project) + "|";
        return baseline.Where(entry => entry.Key[(entry.Key.IndexOf(':') + 1)..].StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
    }

    public static void Write(string path, IReadOnlyDictionary<string, int> baseline)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(baseline, JsonOptions) + "\n");
    }
}
