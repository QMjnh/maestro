using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Maestro.Tests;

/// <summary>The helpers that read other websites' JSON, where anything can be missing.</summary>
public sealed class NetTests
{
    static readonly JsonNode Data = JsonNode.Parse("""{ "a": { "list": [{ "name": "first", "size": 12.0 }, null] }, "name": 5 }""")!;

    [Fact]
    public void PathsReachIntoObjectsAndLists()
    {
        Assert.Equal("first", Data.Str("a.list.0.name"));
        Assert.Equal(12, Data.Num("a.list.0.size"));
    }

    [Theory]
    [InlineData("a.list.1.name")]
    [InlineData("a.list.9.name")]
    [InlineData("a.missing.name")]
    [InlineData("name.deeper")]
    [InlineData("name")] // a number, not a string
    public void WhatIsNotThereIsNull(string path) => Assert.Null(Data.Str(path));

    [Fact]
    public void FindAllKeepsDocumentOrder()
    {
        var node = JsonNode.Parse("""[{ "x": 1 }, { "deep": [{ "x": 2 }] }, { "x": null }]""");
        Assert.Equal([1, 2], Net.FindAll(node, "x").Select(n => n.GetValue<int>()));
    }

    [Theory]
    [InlineData("3:45", 225000L)]
    [InlineData("1:02:03", 3723000L)]
    [InlineData("LIVE", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ClockTimes(string? text, long? ms) => Assert.Equal(ms, Net.ClockToMs(text));

    [Fact]
    public void BrokenPagesGiveNothing()
    {
        var data = new Regex("data = (.*?);");
        Assert.Equal(1, Net.ExtractJson("""data = {"x":1};""", data).Num("x"));
        Assert.Null(Net.ExtractJson("data = {oops;", data));
        Assert.Null(Net.ExtractJson("nothing here", data));
    }
}
