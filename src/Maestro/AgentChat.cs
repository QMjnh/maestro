using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Maestro;

/// <summary>
/// The backend of the Agent panel: a chat with an AI agent that controls Maestro through its own tools (Agent.cs).
/// Agents are driven over the Agent Client Protocol (Acp.cs) and come from the official ACP registry: Claude, Codex,
/// and any other agent in it that runs on Windows.
/// Nothing is downloaded automatically: uninstalled agents prompt the user to install explicitly. What the agent
/// may do besides Maestro's tools is up to the user (AgentAccess.cs). Events stream as {chat: event} messages.
/// </summary>
sealed partial class AgentChat(Action<JsonNode> post) : IDisposable
{
    /// <summary>An agent from the ACP registry. Source is a download (with the command to run inside it as Cmd), or an npm
    /// package when Cmd is null.</summary>
    sealed record AgentInfo(string Id, string Name, string Version, string Description, string Source, string? Cmd, string[] Args,
        Dictionary<string, string> Env, string? Sha256, FeaturedAgent? Featured)
    {
        public string SignIn => Featured?.SignIn ?? $"Sign in to {Name} and try again.";
    }

    /// <summary>What the registry doesn't say about the agents shown first. Commands are how it runs when it's already on
    /// PATH, and Cli is the agent's own CLI when what Maestro installs is a separate adapter for it.</summary>
    sealed record FeaturedAgent(string Id, string Name, string SignIn, string[] Commands, string[]? LoginArgs = null, AgentCli? Cli = null);

    /// <summary>A CLI that an adapter runs. The adapter brings its own copy (hundreds of MB) as the npm package, or runs the
    /// one that the environment variable names.</summary>
    sealed record AgentCli(string[] Commands, string Package, string Variable);

    /// <summary>An agent on this PC. OwnCli is the user's CLI, when the adapter was installed without a copy.</summary>
    sealed record Installed(string[] Command, string? OwnCli = null);

    static readonly FeaturedAgent[] Featured =
    [
        new("claude-acp", "Claude", "Open a terminal, run claude, and sign in.", ["claude-agent-acp.cmd", "claude-agent-acp.exe"],
            Cli: new(["claude.exe"], "@anthropic-ai/claude-agent-sdk", "CLAUDE_CODE_EXECUTABLE")),
        new("codex-acp", "Codex", "Open a terminal and run codex login.", ["codex-acp.cmd", "codex-acp.exe"],
            Cli: new(["codex.exe", "codex.cmd"], "@openai/codex", "CODEX_PATH")),
        new("cursor", "Cursor", "Sign in with Cursor Login, or open a terminal to sign in.", ["cursor-agent.cmd", "cursor-agent.exe"], ["login"]),
        new("antigravity-acp", "Antigravity", "Sign in to Google Antigravity.", []),
        new("opencode", "OpenCode", "Open a terminal and run opencode auth login.", ["opencode.exe", "opencode.cmd"], ["auth", "login"]),
        new("gemini", "Gemini CLI", "Open a terminal and run gemini to sign in.", [], []),
        new("github-copilot-cli", "GitHub Copilot", "Open a terminal and run copilot to sign in with GitHub.", [], ["login"]),
    ];

    const string Registry = "https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json";

    // An empty folder to run agents in, so no project instructions or files are picked up.
    static readonly string Workspace = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Maestro", "agent");
    // Installed adapters (binary or npm), cached by agent id and version.
    static readonly string AgentCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Maestro", "agents");

    readonly SemaphoreSlim gate = new(1);
    readonly SemaphoreSlim registryGate = new(1);
    List<AgentInfo>? catalog;
    AcpConnection? conn;
    AgentInfo? agent;
    JsonNode? capabilities;
    JsonArray authMethods = [];
    string? account;
    string? sessionId;
    JsonArray? configOptions;
    bool inlineInstructions; // the agent can't take a system prompt, so the first message carries it
    volatile bool busy;

    // ---- what the page calls (through Api.cs) ----------------------------------------------------------------------

    public async Task<JsonNode> List()
    {
        var node = HasNode();
        return new JsonObject
        {
            ["agents"] = new JsonArray([.. (await Catalog()).Select(a =>
            {
                var installed = FindInstalled(a) != null;
                var available = installed || a.Cmd != null || node;
                return (JsonNode)new JsonObject
                {
                    ["id"] = a.Id,
                    ["name"] = a.Name,
                    ["description"] = a.Description,
                    ["featured"] = a.Featured != null,
                    ["installed"] = installed,
                    ["available"] = available,
                    ["problem"] = available ? null : "Needs Node.js (nodejs.org)",
                };
            })]),
            ["access"] = AgentAccess.Describe(),
        };
    }

    /// <summary>Change what the agent may do. A running agent is stopped so the next connection starts it with the new
    /// settings and continues the same conversation.</summary>
    public async Task<JsonNode> SetAccess(string level, IEnumerable<string>? custom)
    {
        AgentAccess.Save(level, custom);
        await gate.WaitAsync();
        try
        {
            if (conn != null) await Stop();
        }
        finally
        {
            gate.Release();
        }
        return AgentAccess.Describe();
    }

    /// <summary>Explicitly install an agent into Maestro's local folder.</summary>
    public async Task<JsonNode> Install(string agentId)
    {
        var info = await Find(agentId);
        await gate.WaitAsync();
        try
        {
            await Install(info);
            return new JsonObject { ["ok"] = true };
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Start (or keep) a chat with an agent, resuming an earlier session when one is given.
    /// Never downloads automatically: returns <c>needsInstall</c> when the agent isn't installed yet.</summary>
    public async Task<JsonNode> Connect(string agentId, string? resume)
    {
        var info = await Find(agentId);
        await gate.WaitAsync();
        try
        {
            if (conn is { Alive: true } && agent?.Id == info.Id && sessionId != null && (resume == null || resume == sessionId))
                return Snapshot();

            var installed = FindInstalled(info);
            if (installed == null)
            {
                await Stop();
                agent = info;
                return InstallNeeded(info);
            }

            if (conn is not { Alive: true } || agent?.Id != info.Id)
            {
                await Stop();
                await Start(info, installed);
            }
            sessionId = null;
            try
            {
                var resumed = false;
                if (resume != null)
                {
                    if (capabilities?.At("sessionCapabilities.resume") != null)
                        resumed = await TryResume(resume, "session/resume");
                    else if (capabilities?["loadSession"] is JsonValue lv && lv.TryGetValue<bool>(out var canLoad) && canLoad)
                        resumed = await TryResume(resume, "session/load");
                }
                if (!resumed) await NewSessionLocked();
                return Snapshot();
            }
            catch (AcpException e) when (e.Code == -32000)
            {
                return SignInNeeded(e.Message);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<JsonNode> NewChat()
    {
        await gate.WaitAsync();
        try
        {
            if (conn is not { Alive: true } || agent == null) throw new InvalidOperationException("No agent is running.");
            if (sessionId != null && capabilities?.At("sessionCapabilities.close") != null)
            {
                try { await conn.Request("session/close", new JsonObject { ["sessionId"] = sessionId }, TimeSpan.FromSeconds(10)); }
                catch (Exception e) when (e is AcpException or TimeoutException) { }
            }
            await NewSessionLocked();
            return Snapshot();
        }
        catch (AcpException e) when (e.Code == -32000)
        {
            return SignInNeeded(e.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Prompt(string text, string? handoff = null)
    {
        var c = conn;
        var session = sessionId;
        if (c is not { Alive: true } || session == null) throw new InvalidOperationException("The agent isn't connected.");
        if (busy) throw new InvalidOperationException("The agent is still working on your last message.");
        busy = true;
        var body = string.IsNullOrWhiteSpace(handoff)
            ? text
            : $"[Conversation handoff from previous agent — continue seamlessly from here]\n{handoff.Trim()}\n[End of previous conversation]\n\n{text}";
        var content = inlineInstructions ? $"{AgentAccess.Instructions()}\n\n---\n\n{body}" : body;
        inlineInstructions = false;
        _ = Task.Run(async () =>
        {
            var end = new JsonObject { ["type"] = "turn_end" };
            try
            {
                var result = await c.Request("session/prompt", new JsonObject
                {
                    ["sessionId"] = session,
                    ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = content }),
                });
                end["stopReason"] = result.Str("stopReason");
            }
            catch (Exception e)
            {
                end["error"] = e is AcpException { Code: -32000 } ? $"{agent?.Name} needs you to sign in. {agent?.SignIn}" : e.Message;
            }
            if (conn != c) return;
            busy = false;
            post(end);
        });
    }

    public async Task Cancel()
    {
        if (conn is { Alive: true } c && sessionId != null)
            await c.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId });
    }

    public async Task<JsonNode> SetOption(string configId, JsonNode? value)
    {
        if (conn is not { Alive: true } c || sessionId == null) throw new InvalidOperationException("The agent isn't connected.");
        if (configId is "__legacy_model" or "__legacy_mode")
        {
            var kind = configId["__legacy_".Length..];
            await c.Request("session/set_" + kind, new JsonObject { ["sessionId"] = sessionId, [kind + "Id"] = value?.DeepClone() }, TimeSpan.FromSeconds(30));
            if (Option(configId) is { } option) option["currentValue"] = value?.DeepClone();
            return Snapshot();
        }
        var p = new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId };
        if (value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            p["type"] = "boolean";
            p["value"] = v.GetValue<bool>();
        }
        else p["value"] = value?.DeepClone();
        var result = await c.Request("session/set_config_option", p, TimeSpan.FromSeconds(30));
        if (result?["configOptions"] is JsonArray options) configOptions = options.DeepClone() as JsonArray;
        return Snapshot();
    }

    /// <summary>Sign in with one of the agent's methods. Terminal methods open a console window running the agent's login.</summary>
    public async Task<JsonNode> SignIn(string methodId)
    {
        if (conn is not { Alive: true } c || agent == null) throw new InvalidOperationException("The agent isn't running.");
        var installed = FindInstalled(agent) ?? throw new InvalidOperationException($"{agent.Name} isn't installed.");
        var login = methodId == "__terminal_login" ? agent.Featured?.LoginArgs : null;
        if (login == null)
        {
            var method = authMethods.OfType<JsonObject>().FirstOrDefault(m => m.Str("id") == methodId) ?? throw new ArgumentException("Unknown sign-in method");
            if (method.Str("type") != "terminal")
            {
                await c.Request("authenticate", new JsonObject { ["methodId"] = methodId }, TimeSpan.FromMinutes(5));
                return new JsonObject { ["ok"] = true };
            }
            login = method["args"].Deserialize<string[]>() is { Length: > 0 } args ? args : agent.Args;
        }
        Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"{CommandLine([.. installed.Command, .. login])}\"") { UseShellExecute = true })?.Dispose();
        return new JsonObject { ["terminal"] = true };
    }

    // ---- connection --------------------------------------------------------------------------------------------------

    async Task Start(AgentInfo info, Installed installed)
    {
        Directory.CreateDirectory(Workspace);
        // For all of Maestro, because signing in runs the adapter from a terminal window too.
        if (installed.OwnCli != null) Environment.SetEnvironmentVariable(info.Featured!.Cli!.Variable, installed.OwnCli);
        var start = StartInfo([.. installed.Command, .. info.Args], Workspace);
        foreach (var (k, v) in info.Env) start.Environment[k] = v;
        if (info.Id == "codex-acp") start.Environment["CODEX_CONFIG"] = AgentAccess.CodexConfig(CodexMcpServers()).ToJsonString();

        agent = info;
        account = null;
        authMethods = [];
        Status("starting", $"Starting {info.Name}…");
        var c = new AcpConnection(start);
        conn = c;
        c.Notified += (method, p) => OnNotification(c, method, p);
        c.HandleRequest = OnRequest;
        c.Exited += tail =>
        {
            if (conn != c) return;
            conn = null;
            sessionId = null;
            busy = false;
            var last = tail.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            Status("stopped", $"{info.Name} stopped." + (last != null ? " " + last : ""));
        };

        try
        {
            var init = await c.Request("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientCapabilities"] = new JsonObject
                {
                    ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                    ["terminal"] = false,
                },
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "maestro",
                    ["title"] = "Maestro",
                    ["version"] = typeof(AgentChat).Assembly.GetName().Version?.ToString(3),
                },
            }, TimeSpan.FromMinutes(2));
            capabilities = init?["agentCapabilities"]?.DeepClone();
            authMethods = init?["authMethods"]?.DeepClone() as JsonArray ?? [];
        }
        catch (Exception e) when (e is TimeoutException or IOException or AcpException)
        {
            await Stop();
            throw new InvalidOperationException($"Couldn't start {info.Name}: {(e is IOException ? c.StderrTail() : e.Message)}".Trim());
        }
        Status("ready", null);
    }

    /// <summary>Close the session and stop the agent. Closing matters: Codex won't let a later run resume a session
    /// that another client still holds.</summary>
    async Task Stop()
    {
        var c = conn;
        var session = sessionId;
        conn = null;
        sessionId = null;
        configOptions = null;
        busy = false;
        if (c == null) return;
        if (session != null && c.Alive && capabilities?.At("sessionCapabilities.close") != null)
        {
            try { await c.Request("session/close", new JsonObject { ["sessionId"] = session }, TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception e) when (e is AcpException or TimeoutException or IOException) { }
        }
        c.Dispose();
    }

    async Task NewSessionLocked()
    {
        var result = await conn!.Request("session/new", SessionParams(), TimeSpan.FromMinutes(2));
        sessionId = result.Str("sessionId") ?? throw new InvalidOperationException("The agent didn't start a session.");
        configOptions = ExtractConfigOptions(result);
        await AfterSession();
    }

    async Task<bool> TryResume(string id, string method, bool retry = true)
    {
        var p = SessionParams();
        p["sessionId"] = id;
        try
        {
            JsonNode? result;
            try
            {
                result = await conn!.Request(method, p, TimeSpan.FromMinutes(2));
            }
            catch (AcpException e) when (retry && e.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
            {
                // The run before may still be letting go of it.
                await Task.Delay(2000);
                return await TryResume(id, method, retry: false);
            }
            sessionId = id;
            configOptions = ExtractConfigOptions(result);
            inlineInstructions = false; // it saw them when the session began
            await AfterSession();
            return true;
        }
        catch (Exception e) when (e is AcpException or TimeoutException)
        {
            return false; // the page carries the conversation over to a new session
        }
    }

    JsonObject SessionParams()
    {
        var p = new JsonObject
        {
            ["cwd"] = Workspace,
            ["mcpServers"] = new JsonArray(new JsonObject
            {
                ["name"] = "maestro",
                ["command"] = Environment.ProcessPath,
                ["args"] = new JsonArray("mcp"),
                ["env"] = new JsonArray(),
            }),
        };
        if (capabilities?.At("sessionCapabilities.systemPrompt") is JsonObject sp)
        {
            p["systemPrompt"] = new JsonObject
            {
                ["mode"] = sp.At("mode.override") != null ? "override" : "append",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = AgentAccess.Instructions() }),
            };
            inlineInstructions = false;
        }
        else inlineInstructions = agent?.Id != "codex-acp"; // Codex gets them as developer_instructions (AgentAccess.CodexConfig)

        // Claude: only the tools, settings, and MCP servers the access level allows.
        if (agent?.Id == "claude-acp")
            p["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["options"] = AgentAccess.ClaudeOptions() } };
        return p;
    }

    /// <summary>The permission mode the access level asks for, once a session exists.</summary>
    async Task AfterSession()
    {
        var wanted = agent?.Id switch
        {
            "codex-acp" => AgentAccess.CodexMode(),
            "claude-acp" => AgentAccess.ClaudeMode(),
            _ => null,
        };
        if (wanted == null) return;
        var mode = Option("mode");
        if (mode == null || mode.Str("currentValue") == wanted) return;
        try { await SetOption(mode.Str("id") ?? "mode", wanted); }
        catch (Exception e) when (e is AcpException or TimeoutException) { }
    }

    JsonObject? Option(string categoryOrId) =>
        configOptions?.OfType<JsonObject>().FirstOrDefault(o => o.Str("category") == categoryOrId || o.Str("id") == categoryOrId);

    /// <summary>Normalize ACP configOptions, synthesizing standard options for agents that still return legacy
    /// <c>models</c> or <c>modes</c> fields on session creation.</summary>
    static JsonArray ExtractConfigOptions(JsonNode? sessionResult)
    {
        var list = sessionResult?["configOptions"]?.DeepClone() as JsonArray ?? [];
        AddLegacy("model", "Model", sessionResult?["models"], "currentModelId", "availableModels", "modelId");
        AddLegacy("mode", "Mode", sessionResult?["modes"], "currentModeId", "availableModes", "id");
        return list;

        void AddLegacy(string kind, string name, JsonNode? old, string current, string available, string id)
        {
            if (list.Any(o => o.Str("category") == kind || o.Str("id") == kind) || old.At(available) is not JsonArray { Count: > 0 } choices) return;
            list.Add(new JsonObject
            {
                ["id"] = "__legacy_" + kind,
                ["category"] = kind,
                ["name"] = name,
                ["type"] = "select",
                ["currentValue"] = old.Str(current),
                ["options"] = new JsonArray([.. choices.Select(c => (JsonNode)new JsonObject
                {
                    ["value"] = c.Str(id) ?? c.Str("id") ?? "",
                    ["name"] = c.Str("name") ?? c.Str(id) ?? "",
                    ["description"] = c.Str("description"),
                })]),
            });
        }
    }

    /// <summary>The MCP servers in the user's Codex config, so they can be turned off for Maestro's sessions.</summary>
    static IEnumerable<string> CodexMcpServers()
    {
        var home = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } h
            ? h
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        try
        {
            return McpServerTable().Matches(File.ReadAllText(Path.Combine(home, "config.toml"))).Select(m => m.Groups[1].Value.Trim('"', '\'')).Distinct().ToList();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    [GeneratedRegex(@"^\s*\[mcp_servers\.(""[^""]+""|'[^']+'|[A-Za-z0-9_-]+)\]", RegexOptions.Multiline)]
    private static partial Regex McpServerTable();

    // ---- finding and installing agents -----------------------------------------------------------------------------

    /// <summary>The agents that run on Windows, from the ACP registry (read once per run): the featured ones, then the
    /// rest by name. The last copy is kept on disk for when the registry can't be reached.</summary>
    async Task<List<AgentInfo>> Catalog()
    {
        await registryGate.WaitAsync();
        try
        {
            if (catalog != null) return catalog;
            var copy = Path.Combine(AgentCache, "registry.json");
            JsonNode? registry;
            try
            {
                registry = await Net.GetJson(Registry);
                Directory.CreateDirectory(AgentCache);
                File.WriteAllText(copy, registry.ToJsonString());
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UpstreamException or JsonException or IOException)
            {
                if (!File.Exists(copy)) return []; // offline on the first run: try again next time
                registry = JsonNode.Parse(File.ReadAllText(copy));
            }
            return catalog = [.. (registry?["agents"] as JsonArray ?? []).Select(ReadAgent).OfType<AgentInfo>()
                .OrderBy(a => a.Featured == null ? Featured.Length : Array.IndexOf(Featured, a.Featured))
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];
        }
        finally
        {
            registryGate.Release();
        }
    }

    async Task<AgentInfo> Find(string id) =>
        (await Catalog()).FirstOrDefault(a => a.Id == id) ?? throw new InvalidOperationException("Couldn't find that agent in the ACP registry. Check your internet connection, then try again.");

    /// <summary>A registry entry, or null if it doesn't run on Windows.</summary>
    static AgentInfo? ReadAgent(JsonNode? a)
    {
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? a.At("distribution.binary.windows-aarch64") : null;
        var dist = arm ?? a.At("distribution.binary.windows-x86_64") ?? a.At("distribution.npx");
        var source = dist.Str("archive") ?? dist.Str("package");
        if (source == null || a.Str("id") is not { Length: > 0 } id || id == "opencode-v2") return null; // opencode-v2 is OpenCode again, under an old id
        var featured = Featured.FirstOrDefault(f => f.Id == id);
        return new AgentInfo(id, featured?.Name ?? a.Str("name") ?? id, a.Str("version") ?? "latest", a.Str("description") ?? "", source, dist.Str("cmd"),
            dist!["args"].Deserialize<string[]>() ?? [], dist["env"].Deserialize<Dictionary<string, string>>() ?? [], dist.Str("sha256"), featured);
    }

    /// <summary>The command that runs an agent already on this PC: one Maestro installed
    /// (%LOCALAPPDATA%\Maestro\agents\id\version), or one on PATH. Null if there is none; never downloads.</summary>
    static Installed? FindInstalled(AgentInfo info)
    {
        var dir = Path.Combine(AgentCache, SafeSegment(info.Id));
        var ours = !Directory.Exists(dir) ? null : Directory.GetDirectories(dir)
            .Where(d => File.Exists(Path.Combine(d, ".ready")))
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .Select(Read)
            .FirstOrDefault(i => i != null);
        return ours ?? info.Featured?.Commands.Select(FindOnPath).OfType<string>().Select(c => new Installed([c])).FirstOrDefault();

        Installed? Read(string dir)
        {
            if (CommandIn(dir, info) is not { } command) return null;
            if (File.ReadAllText(Path.Combine(dir, ".ready")) != UsesOwnCli) return new(command);
            return OwnCli(info) is { } cli ? new(command, cli) : null; // the CLI is gone: install again
        }
    }

    const string UsesOwnCli = "uses the CLI on PATH"; // in .ready

    static string? OwnCli(AgentInfo info) => info.Featured?.Cli?.Commands.Select(FindOnPath).FirstOrDefault(c => c != null);

    /// <summary>The command for an agent installed in a folder. An npm package runs with Node directly, because npx could download.</summary>
    static string[]? CommandIn(string dir, AgentInfo info)
    {
        if (info.Cmd != null)
        {
            var cmd = info.Cmd.Replace('/', '\\').TrimStart('.', '\\');
            var exe = Directory.EnumerateFiles(dir, Path.GetFileName(cmd), SearchOption.AllDirectories)
                .OrderByDescending(f => f.EndsWith('\\' + cmd, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
            return exe == null ? null : [exe];
        }
        var at = info.Source.LastIndexOf('@'); // name@version, where the name can start with @ too
        var package = Path.GetFullPath(Path.Combine(dir, "node_modules", at > 0 ? info.Source[..at] : info.Source));
        try
        {
            var bin = JsonNode.Parse(File.ReadAllText(Path.Combine(package, "package.json")))?["bin"];
            var script = bin is JsonObject all ? all.FirstOrDefault().Value : bin;
            return script != null && FindOnPath("node.exe") is { } node ? [node, Path.GetFullPath(Path.Combine(package, script.GetValue<string>()))] : null;
        }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    async Task Install(AgentInfo info)
    {
        Status("installing", $"Installing {info.Name}…");
        var agentDir = Path.Combine(AgentCache, SafeSegment(info.Id));
        var dir = Path.Combine(agentDir, SafeSegment(info.Version));
        var tmp = Path.Combine(agentDir, $"installing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var ownCli = false;
            if (info.Cmd != null) await Download(info, tmp);
            else ownCli = await NpmInstall(info, tmp);
            if (CommandIn(tmp, info) == null) throw new InvalidOperationException($"Installed {info.Name}, but couldn't find its executable.");

            File.WriteAllText(Path.Combine(tmp, ".ready"), ownCli ? UsesOwnCli : info.Version);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.Move(tmp, dir);
        }
        finally
        {
            // Older versions, and whatever a failed install left. One that's still running is locked, and goes next time.
            foreach (var other in Directory.GetDirectories(agentDir).Where(d => d == tmp || (Directory.Exists(dir) && !d.Equals(dir, StringComparison.OrdinalIgnoreCase))))
            {
                try { Directory.Delete(other, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    static async Task Download(AgentInfo info, string dir)
    {
        var archive = Path.Combine(dir, "download");
        await Net.DownloadFile(info.Source, archive);
        if (info.Sha256 != null)
        {
            await using var file = File.OpenRead(archive);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(file)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Download verification failed for {info.Name}.");
        }
        if (info.Source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            File.Move(archive, Path.Combine(dir, Path.GetFileName(info.Cmd!)));
            return;
        }
        if (info.Source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ZipFile.ExtractToDirectory(archive, dir);
        else
        {
            await using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gz, dir, overwriteFiles: false);
        }
        File.Delete(archive);
    }

    /// <summary>Returns whether the adapter will run the user's own CLI, because one that fits it was found.</summary>
    static async Task<bool> NpmInstall(AgentInfo info, string dir)
    {
        var npm = FindOnPath("npm.cmd") ?? throw new InvalidOperationException($"{info.Name} needs Node.js. Install it from nodejs.org, then try again.");
        var fitting = await FittingAdapter(info, dir);
        string[] what = fitting != null ? ["--omit=optional", fitting] : [info.Source]; // the adapter's copy of the CLI is an optional dependency
        var (code, _, errors) = await Run([npm, "install", "--prefix", ".", "--no-audit", "--no-fund", "--loglevel=error", .. what], dir, TimeSpan.FromMinutes(4));
        if (code != 0)
            throw new InvalidOperationException($"Couldn't install {info.Name}: {(NpmError().Match(errors) is { Success: true } m ? m.Groups[1].Value : $"npm stopped with code {code}")}");
        return fitting != null;
    }

    /// <summary>The newest adapter that was built for the CLI on this PC or an older one, or null if there's no such CLI.
    /// npm lists the CLI each adapter version was built with; Claude's comes in an SDK that says which Claude Code it has.</summary>
    static async Task<string?> FittingAdapter(AgentInfo info, string dir)
    {
        if (OwnCli(info) is not { } cli || CliVersion().Match((await Run([cli, "--version"], dir, TimeSpan.FromSeconds(30))).Output) is not { Success: true } own) return null;
        var package = info.Featured!.Cli!.Package;
        var name = info.Source[..info.Source.LastIndexOf('@')];
        var adapters = (await Net.GetJson("https://registry.npmjs.org/" + name))["versions"] as JsonObject ?? [];
        var clis = (await Net.GetJson("https://registry.npmjs.org/" + package))["versions"];
        var newest = adapters
            .Where(a => Version.TryParse(a.Key, out _) && BuiltFor(a.Value) is { } cliVersion && cliVersion <= Version.Parse(own.Value)) // previews don't parse
            .MaxBy(a => Version.Parse(a.Key)).Key;
        return newest == null ? null : $"{name}@{newest}";

        Version? BuiltFor(JsonNode? adapter)
        {
            var version = CliVersion().Match(adapter.Str("dependencies." + package) ?? "").Value;
            return Version.TryParse(clis?[version].Str("claudeCodeVersion") ?? version, out var v) ? v : null;
        }
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex CliVersion();

    static async Task<(int Code, string Output, string Errors)> Run(string[] command, string directory, TimeSpan timeout)
    {
        var start = StartInfo(command, directory);
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.CreateNoWindow = true;
        using var proc = Process.Start(start)!;
        var output = proc.StandardOutput.ReadToEndAsync();
        var errors = proc.StandardError.ReadToEndAsync();
        using var cancel = new CancellationTokenSource(timeout);
        try { await proc.WaitForExitAsync(cancel.Token); }
        catch (OperationCanceledException)
        {
            proc.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"{Path.GetFileName(command[0])} took too long.");
        }
        return (proc.ExitCode, await output, await errors);
    }

    // npm's first line that says what went wrong, after its error codes and paths.
    [GeneratedRegex(@"^npm (?:ERR!|error) (?!code |syscall |errno |path |dest |command )(.+?)\r?$", RegexOptions.Multiline)]
    private static partial Regex NpmError();

    static string SafeSegment(string s) =>
        string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    static bool HasNode() => FindOnPath("node.exe") != null;

    static string? FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs")) // installed since Maestro started
            .Select(dir => Path.Combine(dir, fileName))
            .FirstOrDefault(File.Exists);

    static ProcessStartInfo StartInfo(string[] command, string workingDirectory) =>
        command[0].EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            ? new("cmd.exe", $"/d /s /c \"{CommandLine(command)}\"") { WorkingDirectory = workingDirectory }
            : new(command[0], command[1..]) { WorkingDirectory = workingDirectory };

    static string CommandLine(string[] command) =>
        string.Join(' ', command.Select(s => s.Contains(' ') || s.Contains('"') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s));

    // ---- messages from the agent -----------------------------------------------------------------------------------

    void OnNotification(AcpConnection c, string method, JsonNode? p)
    {
        if (conn != c) return;
        if (method is "auth/status_update" && p?["accounts"] is JsonArray accounts)
        {
            account = accounts.OfType<JsonObject>().FirstOrDefault(a => a["active"]?.GetValue<bool>() == true)?.Str("label");
            post(new JsonObject { ["type"] = "account", ["account"] = account });
            return;
        }
        if (method != "session/update" || p.Str("sessionId") != sessionId || p?["update"] is not JsonObject update) return;
        switch (update.Str("sessionUpdate"))
        {
            case "config_option_update":
                if (update["configOptions"] is JsonArray options) configOptions = options.DeepClone() as JsonArray;
                post(new JsonObject { ["type"] = "options", ["configOptions"] = configOptions?.DeepClone() });
                break;
            case "current_mode_update":
                if (update.Str("currentModeId") is { } modeId && Option("mode") is { } modeOpt)
                {
                    modeOpt["currentValue"] = modeId;
                    post(new JsonObject { ["type"] = "options", ["configOptions"] = configOptions?.DeepClone() });
                }
                break;
            case "agent_message_chunk" or "agent_thought_chunk" or "plan" or "notice":
                post(new JsonObject { ["type"] = "update", ["update"] = update.DeepClone() });
                break;
            case "tool_call" or "tool_call_update":
                if (busy) post(new JsonObject { ["type"] = "update", ["update"] = ToolCall(update) });
                break;
        }
    }

    /// <summary>A tool call, without its (large) output unless it failed.</summary>
    static JsonObject ToolCall(JsonObject u)
    {
        var o = new JsonObject
        {
            ["sessionUpdate"] = u.Str("sessionUpdate"),
            ["toolCallId"] = u.Str("toolCallId"),
            ["name"] = u.Str("name") ?? u.Str("_meta.claudeCode.toolName"),
            ["title"] = u.Str("title"),
            ["status"] = u.Str("status"),
            ["rawInput"] = u["rawInput"]?.DeepClone(),
        };
        if (u.Str("status") == "failed")
            o["error"] = (u["content"] as JsonArray)?.Select(c => c.Str("content.text") ?? c.Str("text")).FirstOrDefault(t => t != null) ?? u["rawOutput"]?.ToJsonString();
        return o;
    }

    /// <summary>Requests from the agent: only permission prompts are expected, answered by the access level.</summary>
    Task<JsonNode?> OnRequest(string method, JsonNode? p)
    {
        if (method != "session/request_permission") throw new AcpException(-32601, "Maestro doesn't offer " + method);
        var allow = AgentAccess.Approves(p?["toolCall"]);
        var options = (p?["options"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var pick = allow
            ? options.FirstOrDefault(o => o.Str("kind") == "allow_once") ?? options.FirstOrDefault(o => o.Str("kind") == "allow_always")
            : options.FirstOrDefault(o => o.Str("kind") == "reject_once") ?? options.FirstOrDefault(o => o.Str("kind") == "reject_always");
        JsonNode outcome = pick != null
            ? new JsonObject { ["outcome"] = "selected", ["optionId"] = pick.Str("optionId") }
            : new JsonObject { ["outcome"] = "cancelled" };
        return Task.FromResult<JsonNode?>(new JsonObject { ["outcome"] = outcome });
    }

    // ---- state for the page ----------------------------------------------------------------------------------------

    JsonObject Snapshot() => new()
    {
        ["agent"] = agent?.Id,
        ["sessionId"] = sessionId,
        ["account"] = account,
        ["busy"] = busy,
        ["configOptions"] = configOptions?.DeepClone(),
    };

    static JsonObject InstallNeeded(AgentInfo info)
    {
        var needsNode = info.Cmd == null && !HasNode();
        var adapter = OwnCli(info) != null;
        return new JsonObject
        {
            ["needsInstall"] = new JsonObject
            {
                ["message"] = adapter ? $"{info.Name}'s ACP adapter isn't installed yet." : $"{info.Name} isn't installed yet.",
                ["detail"] = needsNode ? $"{info.Name} needs Node.js to install. Install Node.js first, then try again."
                    : adapter ? $"{info.Name} is installed on this PC. Maestro only needs a small adapter to connect to it."
                    : $"Installs {info.Name} {info.Version} into Maestro's local folder.",
                ["buttonLabel"] = adapter ? "Install adapter" : $"Install {info.Name}",
                ["needsNode"] = needsNode,
            },
        };
    }

    JsonObject SignInNeeded(string message)
    {
        var methods = new JsonArray([.. authMethods.OfType<JsonObject>().Select(m => (JsonNode)new JsonObject
        {
            ["id"] = m.Str("id"),
            ["name"] = m.Str("name"),
            ["description"] = m.Str("description"),
        })]);
        if (agent?.Featured?.LoginArgs != null && !authMethods.OfType<JsonObject>().Any(m => m.Str("type") == "terminal"))
        {
            methods.Add(new JsonObject
            {
                ["id"] = "__terminal_login",
                ["name"] = "Sign in in terminal",
                ["description"] = $"Open a terminal to sign in to {agent.Name}.",
            });
        }
        return new JsonObject
        {
            ["signIn"] = new JsonObject
            {
                ["message"] = $"{agent?.Name} needs you to sign in. {agent?.SignIn}",
                ["detail"] = message,
                ["methods"] = methods,
            },
        };
    }

    void Status(string state, string? message) => post(new JsonObject { ["type"] = "status", ["state"] = state, ["message"] = message });

    public void Dispose() => Stop().Wait(TimeSpan.FromSeconds(4));
}
