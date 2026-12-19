using Cortex.CodeQuality;

namespace Cortex.CodeQuality.Tests;

public sealed class CommandTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"cortex-quality-{Guid.NewGuid():N}");

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(this.root);
        File.WriteAllText(Path.Combine(this.root, "Demo.csproj"), "<Project />");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Directory.Delete(this.root, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Check_NewViolation_FailsAndCannotBeRatchetAccepted()
    {
        this.WriteSource("class Demo { void Run() {} }");
        Assert.Equal(0, await this.RunAsync("create-baseline"));
        this.WriteSource("class Demo { void Run(int a, int b, int c, int d, int e, int f, int g) {} }");

        Assert.Equal(1, await this.RunAsync("check"));
        Assert.Equal(1, await this.RunAsync("ratchet"));
        Assert.Equal(2, await this.RunAsync("create-baseline"));
    }

    [Fact]
    public async Task Check_PartialClassSplit_CannotEvadeAggregateClassLimit()
    {
        this.WriteSource("partial class Demo {}");
        Assert.Equal(0, await this.RunAsync("create-baseline"));
        var fields = string.Join("\n", Enumerable.Range(0, 260).Select(i => $"int field{i};"));
        this.WriteSource($"partial class Demo {{\n{fields}\n}}");
        File.WriteAllText(Path.Combine(this.root, "Other.cs"), $"partial class Demo {{\n{fields}\n}}");

        Assert.Equal(1, await this.RunAsync("check"));
    }

    [Fact]
    public async Task Check_MalformedBaseline_FailsExplicitly()
    {
        this.WriteSource("class Demo {}");
        Directory.CreateDirectory(Path.Combine(this.root, "quality"));
        File.WriteAllText(Path.Combine(this.root, "quality", "baseline.json"), """{"x":1,"x":2}""");

        Assert.Equal(2, await this.RunAsync("check"));
    }

    [Fact]
    public async Task Check_ReducedDebt_RequiresShrinkingBaseline()
    {
        this.WriteSource("class Demo { void Run(int a, int b, int c, int d, int e, int f, int g) {} }");
        Assert.Equal(0, await this.RunAsync("create-baseline"));
        this.WriteSource("class Demo { void Run() {} }");

        Assert.Equal(1, await this.RunAsync("check"));
        Assert.Equal(0, await this.RunAsync("ratchet"));
        Assert.Equal(0, await this.RunAsync("check"));
    }

    private void WriteSource(string source) => File.WriteAllText(Path.Combine(this.root, "Demo.cs"), source);

    private Task<int> RunAsync(string command) => Program.Main([command, "--root", this.root]);
}
