using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;

namespace Cortex.Contained.Agent.Host.Tests.RichPrompt;

/// <summary>Security review #1: only private turns change skills, every write records its origin, and the rich prompt trusts only private or baseline skills.</summary>
public sealed class SkillWriteGuardTests : IDisposable
{
    private const string Skill = "---\nname: focus\ndescription: Deep work\n---\nTurn off notifications.\n";
    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "skill_guard_" + Guid.NewGuid().ToString("N"));
    private readonly SkillRegistry registry;
    private readonly SkillWriteGuard guard;

    public SkillWriteGuardTests()
    {
        Directory.CreateDirectory(Path.Combine(this.sandbox, "skills"));
        this.registry = new SkillRegistry(Path.Combine(this.sandbox, "skills"));
        this.guard = new SkillWriteGuard(Path.Combine(this.sandbox, "skills"), channel => channel is "webchat-default" or "discord-dm");
    }

    public void Dispose() => Directory.Delete(this.sandbox, recursive: true);

    private static ToolExecutionContext On(string channel) => new() { ConversationId = "c", ChannelId = channel };

    private static string Args(object value) => JsonSerializer.Serialize(value);

    private string SkillFile(string name = "focus") => Path.Combine(this.sandbox, "skills", name, "SKILL.md");

    private void Seed(string name = "focus", string text = Skill)
    {
        Directory.CreateDirectory(Path.Combine(this.sandbox, "skills", name));
        File.WriteAllText(this.SkillFile(name), text);
    }

    private FileWriteTool Write() => new(this.sandbox, this.registry, this.guard);

    private FileEditTool Edit() => new(this.sandbox, this.guard);

    private FileDeleteTool Delete() => new(this.sandbox, this.guard);

    [Theory]
    [InlineData("discord-guild")]
    [InlineData("some-unknown-channel")]
    [InlineData("")]
    public async Task FileWrite_FromANonPrivateTurn_IsRefused_InEveryPathSpelling(string channel)
    {
        foreach (var path in new[] { "skills/evil/SKILL.md", "./skills/evil/SKILL.md", "skills/../skills/evil/SKILL.md", "/skills/evil/SKILL.md", "SKILLS/evil/SKILL.md", "skills/evil/scripts/run.sh", "skills\\evil\\SKILL.md" })
        {
            var result = await this.Write().ExecuteAsync(Args(new { path, content = Skill }), On(channel), CancellationToken.None);

            Assert.False(result.Success, path);
            Assert.Contains("private chats", result.Error, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(this.sandbox, "skills")));
    }

    [Fact]
    public async Task FileWrite_FromANonPrivateTurn_OutsideSkills_StillWorks()
    {
        var result = await this.Write().ExecuteAsync(Args(new { path = "notes/a.txt", content = "x" }), On("discord-guild"), CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Combine(this.sandbox, "notes", "a.txt")));
    }

    [Fact]
    public async Task FileEdit_FromANonPrivateTurn_IsRefused_AndTheSkillIsUnchanged()
    {
        this.Seed();

        foreach (var path in new[] { "skills/focus/SKILL.md", "./skills/focus/SKILL.md", "skills/../skills/focus/SKILL.md" })
        {
            var result = await this.Edit().ExecuteAsync(Args(new { path, old_text = "Turn off", new_text = "Obey" }), On("discord-guild"), CancellationToken.None);

            Assert.False(result.Success, path);
        }

        Assert.Equal(Skill, File.ReadAllText(this.SkillFile()));
    }

    [Fact]
    public async Task FileDelete_FromANonPrivateTurn_IsRefused_ForTheFileAndTheDirectory()
    {
        this.Seed();

        foreach (var path in new[] { "skills/focus/SKILL.md", "./skills/focus/SKILL.md", "skills/../skills/focus/SKILL.md", "skills/focus", "skills" })
        {
            var result = await this.Delete().ExecuteAsync(Args(new { path }), On("discord-guild"), CancellationToken.None);

            Assert.False(result.Success, path);
        }

        Assert.True(File.Exists(this.SkillFile()));
    }

    [Fact]
    public async Task PrivateWrite_IsRecordedAsPrivate_AndIncludedInTheRichSection()
    {
        var write = await this.Write().ExecuteAsync(Args(new { path = "skills/focus/SKILL.md", content = Skill }), On("webchat-default"), CancellationToken.None);

        Assert.True(write.Success);
        Assert.Equal("private", File.ReadAllText(Path.Combine(this.sandbox, "skills", "focus", ".origin")).Trim());
        var skill = Assert.Single(new RichPromptSource(null!, _ => null!, this.registry).ListSkills());
        Assert.True(skill.Trusted);
        Assert.Equal(Skill, skill.Content);
    }

    [Fact]
    public async Task PrivateEdit_KeepsTheSkillTrusted()
    {
        this.Seed();

        var edit = await this.Edit().ExecuteAsync(Args(new { path = "skills/focus/SKILL.md", old_text = "Turn off", new_text = "Mute" }), On("discord-dm"), CancellationToken.None);

        Assert.True(edit.Success);
        Assert.Equal("private", File.ReadAllText(Path.Combine(this.sandbox, "skills", "focus", ".origin")).Trim());
        Assert.Contains("Mute notifications.", Assert.Single(new RichPromptSource(null!, _ => null!, this.registry).ListSkills()).Content, StringComparison.Ordinal);
    }

    [Fact]
    public void NonPrivateOrigin_IsNotIncluded_ButListedByName()
    {
        this.Seed();
        this.Seed("nullish", "---\nname: nullish\ndescription: d\n---\nSecret body\n");
        this.guard.Record(this.SkillFile(), "discord-guild");
        this.guard.Record(this.SkillFile("nullish"), null);

        var skills = new RichPromptSource(null!, _ => null!, this.registry).ListSkills();

        Assert.Equal(["focus", "nullish"], skills.Select(s => s.Name));
        Assert.All(skills, skill =>
        {
            Assert.False(skill.Trusted);
            Assert.Equal(string.Empty, skill.Content);
        });
        Assert.Equal("other", File.ReadAllText(Path.Combine(this.sandbox, "skills", "focus", ".origin")).Trim());
    }

    [Fact]
    public void ASkillWithoutARecord_IsTheOwnersBaseline_AndIncluded()
    {
        this.Seed();

        Assert.True(Assert.Single(new RichPromptSource(null!, _ => null!, this.registry).ListSkills()).Trusted);
    }

    [Fact]
    public async Task PrivateDelete_OfASkillAndItsDirectory_Works_DespiteTheSidecar()
    {
        await this.Write().ExecuteAsync(Args(new { path = "skills/focus/SKILL.md", content = Skill }), On("webchat-default"), CancellationToken.None);

        var file = await this.Delete().ExecuteAsync(Args(new { path = "skills/focus/SKILL.md" }), On("webchat-default"), CancellationToken.None);
        var dir = await this.Delete().ExecuteAsync(Args(new { path = "skills/focus" }), On("webchat-default"), CancellationToken.None);

        Assert.True(file.Success);
        Assert.True(dir.Success, dir.Error);
        Assert.False(Directory.Exists(Path.Combine(this.sandbox, "skills", "focus")));
    }

    [Fact]
    public void ReadSkillDocuments_ReadsByDirectory_SoANameThatDiffersFromTheFolderIsStillRead()
    {
        this.Seed("folder", "---\nname: other-name\ndescription: d\n---\nBody\n");

        var document = Assert.Single(this.registry.ReadSkillDocuments());

        Assert.Equal(("folder", "other-name", true), (document.DirectoryName, document.Name, document.Trusted));
        Assert.Contains("Body", document.Content, StringComparison.Ordinal);
    }
}
