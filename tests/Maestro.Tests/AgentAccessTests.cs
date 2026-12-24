using System.Text.Json.Nodes;

namespace Maestro.Tests;

/// <summary>What the Agent panel's agent may do at each access level.</summary>
[Collection("Store")]
public sealed class AgentAccessTests : IDisposable
{
    readonly TempStore temp = new();

    public AgentAccessTests() => Store.SaveSettings(new Store.Settings());

    public void Dispose() => temp.Dispose();

    static bool Approves(string kind, string name) => AgentAccess.Approves(new JsonObject { ["kind"] = kind, ["name"] = name });

    [Theory]
    [InlineData("minimal")]
    [InlineData("recommended")]
    [InlineData("full")]
    [InlineData("custom")]
    public void MaestrosOwnToolsAlwaysPass(string level)
    {
        AgentAccess.Save(level, []);
        Assert.True(Approves("other", "mcp__maestro__play"));
    }

    [Theory]
    [InlineData("execute", "Bash")]
    [InlineData("edit", "Write")]
    [InlineData("delete", "remove")]
    [InlineData("read", "Read")]
    public void OnlyFullAccessReachesThePc(string kind, string name)
    {
        foreach (var level in new[] { "minimal", "recommended" })
        {
            AgentAccess.Save(level, null);
            Assert.False(Approves(kind, name), level);
        }
        AgentAccess.Save("full", null);
        Assert.True(Approves(kind, name));
    }

    [Fact]
    public void WebSearchNeedsMoreThanMinimal()
    {
        AgentAccess.Save("minimal", null);
        Assert.False(Approves("fetch", "WebFetch"));
        AgentAccess.Save("recommended", null);
        Assert.True(Approves("fetch", "WebFetch"));
    }

    [Fact]
    public void CustomAllowsExactlyWhatWasPicked()
    {
        AgentAccess.Save("custom", ["files_read", "made-up"]);
        Assert.Equal(["files_read"], Store.GetSettings().AgentCustom);
        Assert.True(Approves("read", "Read"));
        Assert.False(Approves("edit", "Edit"));
        Assert.False(Approves("execute", "Bash"));
        Assert.False(Approves("fetch", "WebFetch"));
    }

    [Fact]
    public void EachAgentStartsWithTheSameLimits()
    {
        AgentAccess.Save("recommended", null);
        Assert.Equal("default", AgentAccess.ClaudeMode());
        Assert.Equal("read-only", AgentAccess.CodexMode());
        var tools = AgentAccess.ClaudeOptions()["tools"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
        Assert.Contains("WebSearch", tools);
        Assert.DoesNotContain("Bash", tools);
        var codex = AgentAccess.CodexConfig(["theirs"]);
        Assert.False(codex["features"]!["shell_tool"]!.GetValue<bool>());
        Assert.False(codex["mcp_servers"]!["theirs"]!["enabled"]!.GetValue<bool>());

        AgentAccess.Save("full", null);
        Assert.Equal("bypassPermissions", AgentAccess.ClaudeMode());
        Assert.Equal("agent-full-access", AgentAccess.CodexMode());
    }

    [Fact]
    public void UnknownLevelsAreRefused() => Assert.Throws<ArgumentException>(() => AgentAccess.Save("everything", null));
}
