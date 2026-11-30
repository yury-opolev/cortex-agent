using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class SkillFileWriterTests : IDisposable
{
    private static readonly List<string> Links = [];
    private readonly string root = Path.Combine(Path.GetTempPath(), $"skillwriter-{Guid.NewGuid():N}");

    public SkillFileWriterTests() => Directory.CreateDirectory(this.root);

    public void Dispose()
    {
        foreach (var link in Links)
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link, recursive: false);
            }
        }

        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private static string Skill(string parent, string name)
    {
        var directory = Path.Combine(parent, name);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "SKILL.md");
        File.WriteAllText(file, "---\nname: " + name + "\n---\n- ok");
        return file;
    }

    /// <summary>Creates a symlink, or on Windows without the privilege a junction; false when neither is possible.</summary>
    private static bool TryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            Links.Add(link);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return OperatingSystem.IsWindows() && TryJunction(link, target);
        }
    }

    private static bool TryJunction(string link, string target)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = System.Diagnostics.Process.Start(startInfo);
        process?.WaitForExit();
        if (process is not { ExitCode: 0 })
        {
            return false;
        }

        Links.Add(link);
        return true;
    }

    [Fact]
    public void SkillsRoot_ThatIsALink_IsRefused()
    {
        var real = Path.Combine(this.root, "real");
        Skill(real, "weather");
        var link = Path.Combine(this.root, "skills");
        if (!TryLink(link, real))
        {
            return;
        }

        var writer = new SkillFileWriter(link);

        Assert.Null(writer.Read("weather"));
        Assert.False(writer.Write("weather", "x"));
        Assert.Empty(writer.ListSkills());
    }

    [Fact]
    public void SkillsRoot_ReplacedByALinkAfterConstruction_IsRefusedOnTheNextWrite()
    {
        var skills = Path.Combine(this.root, "skills");
        Skill(skills, "weather");
        var writer = new SkillFileWriter(skills);
        Assert.True(writer.Write("weather", "before"));

        var elsewhere = Path.Combine(this.root, "elsewhere");
        Skill(elsewhere, "weather");
        Directory.Move(skills, Path.Combine(this.root, "moved"));
        if (!TryLink(skills, elsewhere))
        {
            return;
        }

        Assert.False(writer.Write("weather", "after"));
        Assert.DoesNotContain("after", File.ReadAllText(Path.Combine(elsewhere, "weather", "SKILL.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void SkillDirectory_ThatIsALink_IsRefused()
    {
        var skills = Path.Combine(this.root, "skills");
        Directory.CreateDirectory(skills);
        var outside = Path.Combine(this.root, "outside");
        Skill(outside, "weather");
        if (!TryLink(Path.Combine(skills, "weather"), Path.Combine(outside, "weather")))
        {
            return;
        }

        var writer = new SkillFileWriter(skills);

        Assert.Null(writer.Read("weather"));
        Assert.False(writer.Write("weather", "x"));
    }
}
