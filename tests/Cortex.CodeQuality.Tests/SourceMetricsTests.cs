using Cortex.CodeQuality;

namespace Cortex.CodeQuality.Tests;

public sealed class SourceMetricsTests
{
    [Fact]
    public void Measure_CountsDecisionsWithoutCountingNestedFunctionsTwice()
    {
        const string source = """
            namespace Demo;
            class Sample
            {
                bool Run(bool a, bool b)
                {
                    if (a && b) return true;
                    bool Nested() { if (a) return b; return false; }
                    return Nested();
                }
            }
            """;
        var items = Measure(source);

        Assert.Equal(3, Assert.Single(items, x => x.Symbol.EndsWith(".Run(bool,bool)", StringComparison.Ordinal)).Complexity);
        Assert.Equal(2, Assert.Single(items, x => x.Symbol.EndsWith(".Nested()", StringComparison.Ordinal)).Complexity);
    }

    [Fact]
    public void Measure_CountsCodeLinesRatherThanCommentsAndBlankLines()
    {
        const string source = """
            class Sample
            {
                // This entire line is not code.
                void Run()
                {

                    /* Neither is this. */
                    System.Console.WriteLine("if (false) {}");
                }
            }
            """;

        var method = Assert.Single(Measure(source), x => x.Kind == "function");
        Assert.Equal(4, method.CodeLines);
        Assert.Equal(1, method.Complexity);
    }

    [Fact]
    public void Measure_AggregatesPartialClassesAcrossFilesAndKeepsOverloadsDistinct()
    {
        var first = Measure("namespace Demo; partial class Sample { void Run(int x) {} }", "first.cs");
        var second = Measure("namespace Demo; partial class Sample { void Run(string x) {} }", "second.cs");

        var merged = SourceMetrics.Merge(first.Concat(second));

        Assert.Equal(2, Assert.Single(merged, x => x.Kind == "type").CodeLines);
        Assert.Equal(2, merged.Count(x => x.Kind == "function"));
    }

    [Fact]
    public void Measure_IncludesPrimaryConstructorsAccessorsAndLambdaParameters()
    {
        const string source = """
            class Sample(int a, int b, int c, int d, int e, int f, int g)
            {
                bool Value { get { if (true) return true; return false; } }
                System.Func<int, int> Make() => x => x > 0 ? x : -x;
            }
            """;
        var items = Measure(source);

        Assert.Contains(items, x => x.Kind == "function" && x.Parameters == 7);
        Assert.Contains(items, x => x.Symbol.Contains("get", StringComparison.Ordinal) && x.Complexity == 2);
        Assert.Contains(items, x => x.Symbol.Contains("lambda", StringComparison.Ordinal) && x.Complexity == 2);
    }

    [Fact]
    public void Measure_ChecksBothPreprocessorBranches()
    {
        const string source = """
            class Sample {
            #if WINDOWS
                void Run() { if (true) {} }
            #else
                void Run() { if (true) {} if (false) {} }
            #endif
            }
            """;

        Assert.Equal(3, Assert.Single(Measure(source), x => x.Kind == "function").Complexity);
    }

    [Fact]
    public void Measure_FileLocalTypes_AreNotTreatedAsPartialDeclarations()
    {
        var first = Measure("file class Sample {}", "first.cs");
        var second = Measure("file class Sample {}", "second.cs");

        Assert.Equal(2, SourceMetrics.Merge(first.Concat(second)).Count(x => x.Kind == "type"));
    }

    [Fact]
    public void Measure_GenericLocalOverloads_HaveDistinctIdentities()
    {
        const string source = "class Sample { void Run() { void Local<T>() {} void Local<T,U>() {} } }";

        Assert.Equal(3, Measure(source).Count(x => x.Kind == "function"));
    }

    [Fact]
    public void Measure_RejectsInvalidSourceInsteadOfSilentlySkippingIt()
    {
        Assert.Throws<InvalidDataException>(() => Measure("class Sample { void Run( }"));
    }

    [Theory]
    [InlineData("if (a || b) {} else if (a) {}", 4)]
    [InlineData("for (;;) { if (a) break; }", 3)]
    [InlineData("while (a) {} do {} while (b);", 3)]
    [InlineData("try {} catch (System.Exception) {} finally {}", 2)]
    [InlineData("switch (a) { case true: break; default: break; }", 2)]
    [InlineData("return a ? 1 : 0;", 2)]
    [InlineData("return a switch { true => 1, _ => 0 };", 2)]
    public void Measure_DecisionKinds_HaveDocumentedComplexity(string body, int expected)
    {
        var items = Measure($"class Sample {{ int Run(bool a, bool b) {{ {body} }} }}");
        Assert.Equal(expected, Assert.Single(items, x => x.Kind == "function").Complexity);
    }

    private static IReadOnlyList<MetricItem> Measure(string source, string file = "sample.cs")
        => SourceMetrics.Measure(source, file, "src/Demo", isTest: false);
}
