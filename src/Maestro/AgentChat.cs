using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Maestro;

/// <summary>
/// The backend of the Agent panel: a chat with an AI agent that controls Maestro through its own tools (Agent.cs).
/// Agents are driven over the Agent Client Protocol (Acp.cs). AgentCatalog.cs lists them and AgentInstaller.cs finds
/// and installs them. Nothing is downloaded automatically: uninstalled agents prompt the user to install explicitly.
/// What the agent may do besides Maestro's tools is up to the user (AgentAccess.cs). Events stream as {chat: event}
/// messages.
/// </summary>
sealed partial class AgentChat(Action<JsonNode> post) : IDisposable
{
    // An empty folder to run agents in, so no project instructions or files are picked up.
    static readonly string Workspace = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Maestro", "agent");

    readonly SemaphoreSlim gate = new(1);
    AcpConnection? conn;
    AgentInfo? agent;
    JsonNode? capabilities;
    JsonArray authMethods = [];
    string? account;
    string? sessionId;
    JsonArray? configOptions;
    string? resumeError;
    bool inlineInstructions; // the agent can't take a system prompt, so the first message carries it
    volatile bool busy;

    // ---- what the page calls (through Api.cs) ----------------------------------------------------------------------

    public async Task<JsonNode> List()
    {
        await AgentCatalog.Refresh();
        var node = AgentInstaller.FindNode() != null;
        return new JsonObject
        {
            ["agents"] = new JsonArray([.. AgentCatalog.All.Select(a =>
            {
                var installed = AgentInstaller.Find(a) != null;
                var needsNode = a.Binary == null;
                var available = installed || !needsNode || node;
                return (JsonNode)new JsonObject
                {
                    ["id"] = a.Id,
                    ["name"] = a.Name,
                    ["description"] = a.Description,
                    ["featured"] = a.Featured,
                    ["installed"] = installed,
                    ["available"] = available,
                    ["problem"] = available ? null : "Needs Node.js (nodejs.org)",
                    ["distribution"] = a.Binary != null ? "binary" : "npx",
                };
            })]),
            ["current"] = Snapshot(),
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

    /// <summary>Explicitly install an agent's binary or npm package into Maestro's local cache.</summary>
    public async Task<JsonNode> Install(string agentId)
    {
        await AgentCatalog.Refresh();
        var info = AgentCatalog.Find(agentId) ?? throw new ArgumentException("Unknown agent " + agentId);
        await gate.WaitAsync();
        try
        {
            await AgentInstaller.Install(info, message => Status("installing", message));
            return new JsonObject { ["ok"] = true, ["id"] = info.Id, ["installed"] = true };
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
        // Featured agents start from the built-in definitions; only other registry agents wait for the registry.
        var info = AgentCatalog.Find(agentId);
        if (info == null)
        {
            await AgentCatalog.Refresh();
            info = AgentCatalog.Find(agentId) ?? throw new ArgumentException("Unknown agent " + agentId);
        }
        await gate.WaitAsync();
        try
        {
            // By id: the registry may have refreshed the definition since this agent started.
            if (conn is { Alive: true } && agent?.Id == info.Id && sessionId != null && (resume == null || resume == sessionId))
                return Snapshot();

            var installed = AgentInstaller.Find(info);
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
            resumeError = null;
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
                var snap = Snapshot();
                snap["resumed"] = resumed;
                if (resume != null && !resumed) snap["resumeError"] = resumeError ?? "This agent can't continue earlier chats.";
                return snap;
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
        if (configId == "__legacy_model")
        {
            await c.Request("session/set_model", new JsonObject { ["sessionId"] = sessionId, ["modelId"] = value?.DeepClone() }, TimeSpan.FromSeconds(30));
            UpdateOptionValue(configId, value);
            return Snapshot();
        }
        if (configId == "__legacy_mode")
        {
            await c.Request("session/set_mode", new JsonObject { ["sessionId"] = sessionId, ["modeId"] = value?.DeepClone() }, TimeSpan.FromSeconds(30));
            UpdateOptionValue(configId, value);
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
        var installed = AgentInstaller.Find(agent) ?? throw new InvalidOperationException($"{agent.Name} isn't installed.");
        if (methodId == "__terminal_login" && agent.LoginArgs != null)
        {
            var command = AgentInstaller.BuildTerminalCommand(installed, agent.LoginArgs);
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"{command}\"") { UseShellExecute = true })?.Dispose();
            return new JsonObject { ["terminal"] = true };
        }
        var method = authMethods.OfType<JsonObject>().FirstOrDefault(m => m.Str("id") == methodId)
            ?? throw new ArgumentException("Unknown sign-in method");
        if (method.Str("type") == "terminal")
        {
            var extra = (method["args"] as JsonArray)?.Select(a => a?.GetValue<string>() ?? "").ToArray();
            var command = AgentInstaller.BuildTerminalCommand(installed, extra is { Length: > 0 } ? extra : null);
            Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"{command}\"") { UseShellExecute = true })?.Dispose();
            return new JsonObject { ["terminal"] = true };
        }
        await c.Request("authenticate", new JsonObject { ["methodId"] = methodId }, TimeSpan.FromMinutes(5));
        return new JsonObject { ["ok"] = true };
    }

    // ---- connection --------------------------------------------------------------------------------------------------

    async Task Start(AgentInfo info, InstalledLaunch installed)
    {
        Directory.CreateDirectory(Workspace);
        var start = AgentInstaller.CreateStartInfo(installed, Workspace);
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
            resumeError = e.Message;
            return false;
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
        var hasModel = list.OfType<JsonObject>().Any(o => o.Str("category") == "model" || o.Str("id") == "model");
        if (!hasModel && sessionResult?["models"] is JsonObject models && models["availableModels"] is JsonArray availModels && availModels.Count > 0)
        {
            list.Add(new JsonObject
            {
                ["id"] = "__legacy_model",
                ["category"] = "model",
                ["name"] = "Model",
                ["type"] = "select",
                ["currentValue"] = models.Str("currentModelId"),
                ["options"] = new JsonArray([.. availModels.OfType<JsonObject>().Select(m => (JsonNode)new JsonObject
                {
                    ["value"] = m.Str("modelId") ?? m.Str("id") ?? "",
                    ["name"] = m.Str("name") ?? m.Str("modelId") ?? "",
                    ["description"] = m.Str("description"),
                })]),
            });
        }
        var hasMode = list.OfType<JsonObject>().Any(o => o.Str("category") == "mode" || o.Str("id") == "mode");
        if (!hasMode && sessionResult?["modes"] is JsonObject modes && modes["availableModes"] is JsonArray availModes && availModes.Count > 0)
        {
            list.Add(new JsonObject
            {
                ["id"] = "__legacy_mode",
                ["category"] = "mode",
                ["name"] = "Mode",
                ["type"] = "select",
                ["currentValue"] = modes.Str("currentModeId"),
                ["options"] = new JsonArray([.. availModes.OfType<JsonObject>().Select(m => (JsonNode)new JsonObject
                {
                    ["value"] = m.Str("id") ?? "",
                    ["name"] = m.Str("name") ?? m.Str("id") ?? "",
                    ["description"] = m.Str("description"),
                })]),
            });
        }
        return list;
    }

    void UpdateOptionValue(string id, JsonNode? value)
    {
        if (configOptions?.OfType<JsonObject>().FirstOrDefault(o => o.Str("id") == id) is { } opt)
            opt["currentValue"] = value?.DeepClone();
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
        ["agentName"] = agent?.Name,
        ["connected"] = conn is { Alive: true } && sessionId != null,
        ["sessionId"] = sessionId,
        ["account"] = account,
        ["busy"] = busy,
        ["configOptions"] = configOptions?.DeepClone(),
    };

    JsonObject InstallNeeded(AgentInfo info)
    {
        var needsNode = info.Binary == null;
        var hasNode = !needsNode || AgentInstaller.FindNode() != null;
        var hasNativeCli = info.NativeCli is { Length: > 0 } && info.NativeCli.Any(c => AgentInstaller.FindOnPath(c) != null);
        var message = hasNativeCli
            ? $"{info.Name}'s ACP adapter isn't installed yet."
            : $"{info.Name} isn't installed yet.";
        var detail = !hasNode
            ? $"{info.Name} needs Node.js to install. Install Node.js first, then try again."
            : hasNativeCli
                ? $"{info.Name} is installed on this PC. Install its ACP adapter into Maestro's local folder so Maestro can connect to it."
                : info.Binary != null
                    ? $"Downloads {info.Name} ({info.Version}) into Maestro's local folder."
                    : $"Installs {info.Npx!.Package} into Maestro's local folder.";
        return new JsonObject
        {
            ["agent"] = info.Id,
            ["agentName"] = info.Name,
            ["needsInstall"] = new JsonObject
            {
                ["message"] = message,
                ["detail"] = detail,
                ["buttonLabel"] = hasNativeCli ? "Install adapter" : $"Install {info.Name}",
                ["available"] = hasNode,
                ["needsNode"] = !hasNode,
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
        if (agent?.LoginArgs != null && !authMethods.OfType<JsonObject>().Any(m => m.Str("type") == "terminal"))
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
            ["agent"] = agent?.Id,
            ["agentName"] = agent?.Name,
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
