using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class RuleTargetFilesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"targets-{Guid.NewGuid():N}");
    private readonly string skills;

    public RuleTargetFilesTests()
    {
        this.skills = Path.Combine(this.root, "skills");
        Directory.CreateDirectory(Path.Combine(this.skills, "weather"));
        File.WriteAllText(Path.Combine(this.skills, "weather", "SKILL.md"), "---\nname: weather\ndescription: x\n---\n## Steps\n- Look outside");
        Directory.CreateDirectory(Path.Combine(this.skills, "empty"));
    }

    public void Dispose()
    {
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private RuleTargetFiles Files(out SelfNotesStore notes, out SkillRegistry registry)
    {
        notes = new SelfNotesStore(Path.Combine(this.root, "self-notes.md"));
        registry = new SkillRegistry(this.skills);
        return new RuleTargetFiles(notes, new SkillFileWriter(this.skills), registry);
    }

    [Fact]
    public void SelfNotes_ReadAndWrite()
    {
        var files = this.Files(out var notes, out _);

        Assert.True(files.Write(RuleTargets.SelfNotes, "## Rules\n- Be brief"));

        Assert.Equal("## Rules\n- Be brief", files.Read(RuleTargets.SelfNotes));
        Assert.Equal("## Rules\n- Be brief", notes.Read());
    }

    [Fact]
    public void ExistingSkill_IsWritten_AndTheRegistryRescans()
    {
        var files = this.Files(out _, out var registry);
        Assert.Single(registry.GetSkillsSummary());
        Directory.CreateDirectory(Path.Combine(this.skills, "later"));
        File.WriteAllText(Path.Combine(this.skills, "later", "SKILL.md"), "---\nname: later\ndescription: y\n---\n");

        Assert.True(files.Write(RuleTargets.Skill("weather"), "---\nname: weather\ndescription: x\n---\n## Steps\n- Look at the radar"));

        Assert.Contains("radar", File.ReadAllText(Path.Combine(this.skills, "weather", "SKILL.md")), StringComparison.Ordinal);
        Assert.Equal(2, registry.GetSkillsSummary().Count);
    }

    [Theory]
    [InlineData("skill:../escape")]
    [InlineData("skill:..")]
    [InlineData("skill:empty")]
    [InlineData("skill:missing")]
    [InlineData("skill:")]
    [InlineData("personality")]
    public void InvalidOrMissingTargets_AreRefused(string target)
    {
        var files = this.Files(out _, out _);

        Assert.Null(files.Read(target));
        Assert.False(files.Write(target, "x"));
    }

    [Fact]
    public void ListSkills_OnlyExistingValidSkills()
    {
        Assert.Equal(["weather"], this.Files(out _, out _).ListSkills());
    }
}
