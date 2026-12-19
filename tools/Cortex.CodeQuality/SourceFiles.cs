namespace Cortex.CodeQuality;

internal static class SourceFiles
{
    private static readonly HashSet<string> excludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".worktrees", "lib", "artifacts",
    };

    public static IReadOnlyList<MetricItem> Measure(string root, string? project)
    {
        var files = Walk(project ?? root).ToArray();
        var projects = Walk(root).Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetDirectoryName(p)!)
            .OrderByDescending(p => p.Length).ToArray();
        var items = new List<MetricItem>();
        foreach (var file in files.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            var owner = projects.FirstOrDefault(p => IsWithin(file, p))
                ?? throw new InvalidDataException($"C# source has no owning project: {file}");
            var relative = Relative(root, file);
            var isTest = relative.StartsWith("tests/", StringComparison.Ordinal);
            items.AddRange(SourceMetrics.Measure(File.ReadAllText(file), relative, Relative(root, owner), isTest));
        }

        return SourceMetrics.Merge(items);
    }

    public static string Relative(string root, string path)
        => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static bool IsWithin(string file, string directory)
        => file.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Walk(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException($"Refusing source-tree symlink/reparse point: {entry.FullName}");
            }

            if (entry is DirectoryInfo child)
            {
                if (!excludedDirectories.Contains(child.Name))
                {
                    foreach (var file in Walk(child.FullName))
                    {
                        yield return file;
                    }
                }
            }
            else
            {
                yield return entry.FullName;
            }
        }
    }
}
