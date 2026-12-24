using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maestro;

sealed record BinaryDist(string Archive, string Cmd, string[] Args, Dictionary<string, string> Env, string? Sha256);
sealed record NpxDist(string Package, string[] Args, Dictionary<string, string> Env);
sealed record AgentInfo(
    string Id,
    string Name,
    string Version,
    string Description,
    string SignIn,
    bool Featured,
    BinaryDist? Binary,
    NpxDist? Npx,
    string[]? LoginArgs = null,
    string[]? PathCommands = null,
    string[]? NativeCli = null);

/// <summary>
/// The agents the Agent panel offers: the featured ones below, and every other agent in the official ACP registry
/// (https://agentclientprotocol.com) that runs on Windows.
/// </summary>
static class AgentCatalog
{
    // Built-in featured agents (with offline fallback distributions). Refresh() updates them from the live
    // ACP registry and appends all other Windows-compatible registry agents.
    static readonly AgentInfo[] BuiltIn =
    [
        new("claude-acp", "Claude", "0.109.1", "Anthropic's Claude coding agent",
            "Open a terminal, run claude, and sign in.", true, null,
            new("@agentclientprotocol/claude-agent-acp@0.109.1", [], []),
            null, ["claude-agent-acp.cmd", "claude-agent-acp.exe"], ["claude.exe", "claude.cmd"]),
        new("codex-acp", "Codex", "2.9.0", "OpenAI's Codex coding agent",
            "Open a terminal and run codex login.", true, null,
            new("@agentclientprotocol/codex-acp@2.9.0", [], []),
            null, ["codex-acp.cmd", "codex-acp.exe"], ["codex.exe", "codex.cmd"]),
        new("cursor", "Cursor", "2026.11.19", "Cursor's coding agent",
            "Sign in with Cursor Login, or open a terminal to sign in.", true,
            new("https://downloads.cursor.com/lab/2026.11.19-f005e9d/windows/x64/agent-cli-package.zip",
                @"./dist-package\cursor-agent.cmd", ["acp"], [], null), null,
            ["login"], ["cursor-agent.cmd", "cursor-agent.exe"], ["cursor.cmd", "cursor.exe"]),
        new("antigravity-acp", "Antigravity", "1.5.2", "Google Antigravity coding agent",
            "Sign in to Google Antigravity.", true,
            new("https://dl.google.com/agy-extensions/releases/windows/agy-acp-server-1.5.2-windows-x86_64.zip",
                "./agy_acp_server.exe", [], [], "5cbadd4f4df698572473d8890fc26ec2dc1724501f06e3a963941daec2bd21d6"), null,
            null, ["agy_acp_server.exe"]),
        new("opencode", "OpenCode", "2.3.2", "The open source coding agent",
            "Open a terminal and run opencode auth login.", true,
            new("https://github.com/anomalyco/opencode/releases/download/v2.3.2/opencode-windows-x64.zip",
                "./opencode.exe", ["acp"], [], "8ad59f1992a0594d8bd72b5ed3be1f5bfffcd9d1756853eec7e5d3141c25be1f"), null,
            ["auth", "login"], ["opencode.exe", "opencode.cmd"]),
        new("gemini", "Gemini CLI", "0.70.0", "Google's official CLI for Gemini",
            "Open a terminal and run gemini to sign in.", true, null,
            new("@google/gemini-cli@0.70.0", ["--acp"], []), []),
        new("github-copilot-cli", "GitHub Copilot", "1.0.114", "GitHub's AI pair programmer",
            "Open a terminal and run copilot to sign in with GitHub.", true, null,
            new("@github/copilot@1.0.114", ["--acp"], []), ["login"]),
    ];

    const string Registry = "https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json";

    static readonly SemaphoreSlim Gate = new(1);
    static IReadOnlyList<AgentInfo>? catalog;

    public static IReadOnlyList<AgentInfo> All => catalog ?? BuiltIn;

    public static AgentInfo? Find(string id) => All.FirstOrDefault(a => a.Id == id);

    /// <summary>Load all Windows-compatible agents from the ACP registry (once per run), merging into our featured
    /// list and falling back to built-in definitions when offline.</summary>
    public static async Task Refresh()
    {
        if (catalog != null) return;
        await Gate.WaitAsync();
        try
        {
            if (catalog != null) return;
            var registry = await Net.GetJson(Registry);
            var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in (registry["agents"] as JsonArray ?? []).OfType<JsonObject>())
                if (item.Str("id") is { Length: > 0 } id) byId[id] = item;

            var result = new List<AgentInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var b in BuiltIn)
            {
                seen.Add(b.Id);
                if (byId.TryGetValue(b.Id, out var raw))
                {
                    var bin = ParseBinary(raw["distribution"]?["binary"] as JsonObject) ?? b.Binary;
                    var npx = ParseNpx(raw["distribution"]?["npx"] as JsonObject) ?? b.Npx;
                    var ver = raw.Str("version") is { Length: > 0 } v ? v : b.Version;
                    var desc = raw.Str("description") is { Length: > 0 } d ? d : b.Description;
                    result.Add(b with { Version = ver, Description = desc, Binary = bin, Npx = npx });
                }
                else
                {
                    result.Add(b);
                }
            }

            var extras = new List<AgentInfo>();
            foreach (var (id, raw) in byId)
            {
                if (seen.Contains(id) || id.Equals("opencode-v2", StringComparison.OrdinalIgnoreCase)) continue;
                var bin = ParseBinary(raw["distribution"]?["binary"] as JsonObject);
                var npx = ParseNpx(raw["distribution"]?["npx"] as JsonObject);
                if (bin == null && npx == null) continue;
                var name = raw.Str("name") ?? id;
                var ver = raw.Str("version") ?? "latest";
                var desc = raw.Str("description") ?? "";
                extras.Add(new AgentInfo(id, name, ver, desc, $"Sign in to {name} and try again.", false, bin, npx));
            }
            extras.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            result.AddRange(extras);
            catalog = result;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException or JsonException)
        {
            catalog = BuiltIn; // offline: use built-in definitions
        }
        finally
        {
            Gate.Release();
        }
    }

    static BinaryDist? ParseBinary(JsonObject? binObj)
    {
        if (binObj == null) return null;
        var keys = RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? new[] { "windows-aarch64", "windows-x86_64" }
            : new[] { "windows-x86_64" };
        JsonObject? entry = null;
        foreach (var k in keys)
        {
            if (binObj[k] is JsonObject o) { entry = o; break; }
        }
        if (entry == null) return null;
        var archive = entry.Str("archive");
        var cmd = entry.Str("cmd");
        if (string.IsNullOrEmpty(archive) || string.IsNullOrEmpty(cmd)) return null;
        return new BinaryDist(archive, cmd, ReadStringArray(entry["args"]), ReadStringMap(entry["env"]), entry.Str("sha256"));
    }

    static NpxDist? ParseNpx(JsonObject? npxObj)
    {
        if (npxObj == null) return null;
        var pkg = npxObj.Str("package");
        if (string.IsNullOrEmpty(pkg)) return null;
        return new NpxDist(pkg, ReadStringArray(npxObj["args"]), ReadStringMap(npxObj["env"]));
    }

    static string[] ReadStringArray(JsonNode? node) =>
        (node as JsonArray)?.Select(n => n?.GetValue<string>()).Where(s => s != null).Cast<string>().ToArray() ?? [];

    static Dictionary<string, string> ReadStringMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>();
        if (node is JsonObject obj)
            foreach (var (k, v) in obj)
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) map[k] = s;
        return map;
    }
}
