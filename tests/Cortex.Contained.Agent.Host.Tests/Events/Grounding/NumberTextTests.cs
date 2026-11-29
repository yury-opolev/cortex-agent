using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class NumberTextTests
{
    [Theory]
    [InlineData("7", 7, 1, 1)]
    [InlineData("7,8", 7.8, 0.1, 3)]
    [InlineData("72.4", 72.4, 0.1, 4)]
    [InlineData("1,234", 1234, 1, 5)]
    [InlineData("8.432", 8432, 1, 5)]
    [InlineData("8 432", 8432, 1, 5)]
    [InlineData("2 100 000", 2_100_000, 1, 9)]
    [InlineData("0,125", 0.125, 0.001, 5)]
    [InlineData("1234.567", 1234.567, 0.001, 8)]
    [InlineData("1.234,5", 1234.5, 0.1, 7)]
    [InlineData("1,234.5", 1234.5, 0.1, 7)]
    [InlineData("12,34,567", 12, 1, 2)]
    [InlineData("1½", 1.5, 0.5, 2)]
    [InlineData("7, 8", 7, 1, 1)]
    public void Read_EnglishAndDanishNumbers(string text, double value, double step, int end)
    {
        var token = NumberText.Read(text, 0, new bool[text.Length]);

        Assert.NotNull(token);
        Assert.Equal(value, token.Value.Value, precision: 9);
        Assert.Equal(step, token.Value.Step, precision: 9);
        Assert.Equal(end, token.Value.End);
    }

    [Fact]
    public void Read_StopsAtTakenCharacters()
    {
        var taken = new bool[5];
        taken[2] = true;

        Assert.Equal(1, NumberText.Read("1,234", 0, taken)!.Value.End);
    }
}
