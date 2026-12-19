namespace Cortex.CodeQuality;

internal sealed record QualityOptions(string Command, string Root, string? Project, string? Report, string? Base)
{
    public static QualityOptions Parse(string[] args)
    {
        var command = args.Length == 0 ? "check" : args[0];
        ValidateCommand(command);

        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 1; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length || args[index] is not ("--root" or "--project" or "--report" or "--base"))
            {
                throw new ArgumentException($"Unknown or incomplete option: {args[index]}");
            }

            options.Add(args[index], args[index + 1]);
        }

        var root = Path.GetFullPath(options.GetValueOrDefault("--root", Directory.GetCurrentDirectory()));
        var project = options.GetValueOrDefault("--project");
        if (project is not null)
        {
            project = Path.GetFullPath(project);
            if (!project.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("--project must be a directory inside --root.");
            }
        }

        if (project is not null && command != "check")
        {
            throw new ArgumentException("--project is only supported by check.");
        }

        return new(command, root, project, options.GetValueOrDefault("--report"), options.GetValueOrDefault("--base"));
    }

    private static void ValidateCommand(string command)
    {
        if (command is not ("check" or "create-baseline" or "ratchet" or "report"))
        {
            throw new ArgumentException("Command must be check, report, create-baseline or ratchet.");
        }
    }
}
