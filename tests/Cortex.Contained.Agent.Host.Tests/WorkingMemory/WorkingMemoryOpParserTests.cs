using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryOpParserTests
{
    private const string Contract = """
        {"ops":[
          {"op":"update","id":"wm_a","state":"leg press done","refs":["msg:5","ev_9"]},
          {"op":"add","title":"Azure deploy","state":"v0.2.367 healthy","refs":["msg:6"]},
          {"op":"drop","id":"wm_b"},
          {"op":"retitle","id":"wm_c","title":"Gym (Day B)"}
         ],
         "order":["wm_c","wm_a"]}
        """;

    [Fact]
    public void Parse_TheContract_ReadsEveryOpKindAndTheOrder()
    {
        var edit = WorkingMemoryOpParser.Parse(Contract);

        Assert.NotNull(edit);
        Assert.Equal([WorkingMemoryOpKind.Update, WorkingMemoryOpKind.Add, WorkingMemoryOpKind.Drop, WorkingMemoryOpKind.Retitle], edit.Ops.Select(o => o.Kind));
        Assert.Equal("wm_a", edit.Ops[0].Id);
        Assert.Equal("leg press done", edit.Ops[0].State);
        Assert.Equal(["msg:5", "ev_9"], edit.Ops[0].Refs);
        Assert.Equal("Azure deploy", edit.Ops[1].Title);
        Assert.Equal("Gym (Day B)", edit.Ops[3].Title);
        Assert.Equal(["wm_c", "wm_a"], edit.Order);
        Assert.Equal(0, edit.UnknownOps);
    }

    [Fact]
    public void Parse_CodeFenceAndProse_AreStripped()
    {
        var edit = WorkingMemoryOpParser.Parse("Here you go:\n```json\n{\"ops\":[{\"op\":\"drop\",\"id\":\"wm_a\"}]}\n```");

        Assert.Equal(WorkingMemoryOpKind.Drop, Assert.Single(edit!.Ops).Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("{\"threads\":[]}")]
    [InlineData("{\"ops\":{}}")]
    [InlineData("[1,2]")]
    public void Parse_InvalidOutput_ReturnsNull(string? content)
    {
        Assert.Null(WorkingMemoryOpParser.Parse(content));
    }

    [Fact]
    public void Parse_EmptyOps_IsAValidNoChange()
    {
        var edit = WorkingMemoryOpParser.Parse("{\"ops\":[]}");

        Assert.NotNull(edit);
        Assert.Empty(edit.Ops);
        Assert.Null(edit.Order);
    }

    [Fact]
    public void Parse_UnknownOrMalformedOps_AreCountedNotApplied()
    {
        var edit = WorkingMemoryOpParser.Parse("{\"ops\":[{\"op\":\"rewrite\",\"threads\":[]},42,{\"op\":\"DROP\",\"id\":\"wm_a\"}]}");

        Assert.Equal(2, edit!.UnknownOps);
        Assert.Equal(WorkingMemoryOpKind.Drop, Assert.Single(edit.Ops).Kind);
    }

    [Fact]
    public void Parse_NonStringRefsAndFields_AreIgnored()
    {
        var edit = WorkingMemoryOpParser.Parse("{\"ops\":[{\"op\":\"update\",\"id\":7,\"state\":\"s\",\"refs\":[\"msg:1\",3,null]}]}");

        var op = Assert.Single(edit!.Ops);
        Assert.Null(op.Id);
        Assert.Equal(["msg:1"], op.Refs);
    }
}
