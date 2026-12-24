using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maestro;

/// <summary>How to run an agent that is installed on this PC.</summary>
sealed record InstalledLaunch(string File, string[] PrefixArgs, string[] Args, Dictionary<string, string> Env);

/// <summary>Node.js on this PC, and how to run its npm.</summary>
sealed record NodeInstall(string NodeExe, string? NpmCli, string? NpmCmd);

/// <summary>
/// Finds agents already installed on this PC and installs new ones (a binary or an npm package) into Maestro's own
/// folder. Only <see cref="Install"/> downloads anything, and it runs only when the user asks for it.
/// </summary>
static class AgentInstaller
{
    // Installed adapters (binary or npm), cached by agent id and version.
    static readonly string AgentCache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Maestro", "agents");

    // ---- finding what's installed ------------------------------------------------------------------------------------

    /// <summary>Locate an already-installed adapter (Maestro's local cache, npm's _npx cache, global npm
    /// packages, or a known native ACP CLI on PATH). Returns null if not installed — never downloads.</summary>
    public static InstalledLaunch? Find(AgentInfo info)
    {
        // 1. Maestro's own cache (%LOCALAPPDATA%\Maestro\agents\<id>\<version>).
        var agentDir = Path.Combine(AgentCache, SafeSegment(info.Id));
        if (Directory.Exists(agentDir))
        {
            var candidates = new List<string>();
            var exact = Path.Combine(agentDir, SafeSegment(info.Version));
            if (Directory.Exists(exact)) candidates.Add(exact);
            foreach (var d in Directory.GetDirectories(agentDir).OrderByDescending(Directory.GetLastWriteTimeUtc))
                if (!Path.GetFullPath(d).Equals(Path.GetFullPath(exact), StringComparison.OrdinalIgnoreCase))
                    candidates.Add(d);

            foreach (var dir in candidates)
            {
                if (!File.Exists(Path.Combine(dir, ".ready"))) continue;
                if (info.Binary is { } bin && ResolveBinaryPath(dir, bin.Cmd) is { } binExe)
                    return new InstalledLaunch(binExe, [], bin.Args, bin.Env);
                if (info.Npx is { } npx && ResolveNpmLaunch(dir, npx) is { } npmLaunch)
                    return npmLaunch;
            }
        }

        // 2. Existing npm installs (npx cache and global node_modules), preferring the newest matching package version.
        if (info.Npx is { } npmDist)
        {
            var best = FindExistingNpmPackage(npmDist);
            if (best != null) return best;
        }

        // 3. Native ACP CLIs already installed by the user on PATH (e.g. opencode, cursor-agent, claude-agent-acp).
        if (info.PathCommands is { Length: > 0 })
        {
            var args = info.Binary?.Args ?? info.Npx?.Args ?? [];
            var env = info.Binary?.Env ?? info.Npx?.Env ?? [];
            foreach (var cmd in info.PathCommands)
            {
                if (FindOnPath(cmd) is { } found)
                    return new InstalledLaunch(found, [], args, env);
            }
        }
        return null;
    }

    /// <summary>Search npm's _npx cache and global node_modules for an already-installed copy of the package,
    /// without invoking npm or downloading anything.</summary>
    static InstalledLaunch? FindExistingNpmPackage(NpxDist npx)
    {
        var pkgName = PackageName(npx.Package);
        var pkgRel = pkgName.Replace('/', Path.DirectorySeparatorChar);
        var roots = new List<string>();

        // _npx cache directories (each hashed subdirectory has its own node_modules/).
        foreach (var cacheDir in NpmCacheDirs())
        {
            var npxDir = Path.Combine(cacheDir, "_npx");
            if (!Directory.Exists(npxDir)) continue;
            try
            {
                foreach (var hashDir in Directory.GetDirectories(npxDir))
                    roots.Add(hashDir);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Global npm prefix directories (prefix/node_modules/<pkg>).
        foreach (var prefix in NpmPrefixDirs())
            roots.Add(prefix);

        InstalledLaunch? best = null;
        Version? bestVer = null;
        foreach (var root in roots)
        {
            var pkgJson = Path.Combine(root, "node_modules", pkgRel, "package.json");
            if (!File.Exists(pkgJson)) continue;
            var launch = ResolveNpmLaunch(root, npx);
            if (launch == null) continue;
            var ver = ReadPackageVersion(pkgJson);
            if (best == null || (ver != null && (bestVer == null || ver > bestVer)))
            {
                best = launch;
                bestVer = ver;
            }
        }
        return best;
    }

    static Version? ReadPackageVersion(string pkgJsonPath)
    {
        try
        {
            var s = JsonNode.Parse(File.ReadAllText(pkgJsonPath)).Str("version");
            if (string.IsNullOrEmpty(s)) return null;
            var core = s.Split('-', '+')[0];
            return Version.TryParse(core, out var v) ? v : null;
        }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    static IEnumerable<string> NpmCacheDirs()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("NPM_CONFIG_CACHE"),
            Environment.GetEnvironmentVariable("npm_config_cache"),
            ReadNpmrc("cache"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "npm-cache"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm-cache"),
        };
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c) && seen.Add(Path.GetFullPath(c)))
                yield return c;
    }

    static IEnumerable<string> NpmPrefixDirs()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("NPM_CONFIG_PREFIX"),
            Environment.GetEnvironmentVariable("npm_config_prefix"),
            ReadNpmrc("prefix"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
        };
        if (FindOnPath("npm.cmd") is { } npmCmd) candidates.Add(Path.GetDirectoryName(npmCmd));
        foreach (var c in candidates)
            if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(Path.Combine(c, "node_modules")) && seen.Add(Path.GetFullPath(c)))
                yield return c;
    }

    static string? ReadNpmrc(string key)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".npmrc");
        try
        {
            if (!File.Exists(path)) return null;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (!line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                return line[(eq + 1)..].Trim().Trim('"', '\'');
            }
        }
        catch (IOException) { }
        return null;
    }

    public static string? FindOnPath(string fileName)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        foreach (var dir in dirs)
        {
            var path = Path.Combine(dir, fileName);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>Node.js on PATH (with npm-cli.js beside it or npm.cmd on PATH).</summary>
    public static NodeInstall? FindNode()
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs"));
        string? nodeExe = null;
        string? npmCmd = null;
        foreach (var dir in dirs)
        {
            var n = Path.Combine(dir, "node.exe");
            var cli = Path.Combine(dir, "node_modules", "npm", "bin", "npm-cli.js");
            if (File.Exists(n) && File.Exists(cli)) return new NodeInstall(n, cli, null);
            if (nodeExe == null && File.Exists(n)) nodeExe = n;
            if (npmCmd == null && File.Exists(Path.Combine(dir, "npm.cmd"))) npmCmd = Path.Combine(dir, "npm.cmd");
        }
        return nodeExe != null ? new NodeInstall(nodeExe, null, npmCmd) : null;
    }

    // ---- running it --------------------------------------------------------------------------------------------------

    public static ProcessStartInfo CreateStartInfo(InstalledLaunch launch, string workingDirectory)
    {
        var allArgs = launch.PrefixArgs.Concat(launch.Args).ToArray();
        ProcessStartInfo start;
        if (launch.File.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || launch.File.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var cmdLine = string.Join(" ", new[] { launch.File }.Concat(allArgs).Select(Quote));
            start = new ProcessStartInfo("cmd.exe", $"/d /s /c \"{cmdLine}\"") { WorkingDirectory = workingDirectory };
        }
        else
        {
            start = new ProcessStartInfo(launch.File) { WorkingDirectory = workingDirectory };
            foreach (var a in allArgs) start.ArgumentList.Add(a);
        }
        foreach (var (k, v) in launch.Env) start.Environment[k] = v;
        return start;
    }

    public static string BuildTerminalCommand(InstalledLaunch launch, string[]? overrideArgs)
    {
        var args = overrideArgs ?? launch.Args;
        return string.Join(" ", new[] { launch.File }.Concat(launch.PrefixArgs).Concat(args).Select(Quote));
    }

    static string Quote(string s) => s.Contains(' ') || s.Contains('"') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;

    // ---- installing --------------------------------------------------------------------------------------------------

    /// <param name="progress">Told what's happening, in words for the user.</param>
    public static Task Install(AgentInfo info, Action<string> progress) => info switch
    {
        { Binary: { } bin } => InstallBinary(info, bin, progress),
        { Npx: { } npx } => InstallNpm(info, npx, progress),
        _ => throw new InvalidOperationException($"{info.Name} has no Windows package in the ACP registry."),
    };

    static async Task InstallBinary(AgentInfo info, BinaryDist bin, Action<string> progress)
    {
        var agentDir = Path.Combine(AgentCache, SafeSegment(info.Id));
        var dir = Path.Combine(agentDir, SafeSegment(info.Version));
        if (File.Exists(Path.Combine(dir, ".ready")) && ResolveBinaryPath(dir, bin.Cmd) != null) return;

        progress($"Downloading {info.Name}…");
        Directory.CreateDirectory(agentDir);
        var tmpArchive = Path.Combine(agentDir, $"download-{Guid.NewGuid():N}");
        var tmpDir = Path.Combine(agentDir, $"extract-{Guid.NewGuid():N}");
        try
        {
            await Net.DownloadFile(bin.Archive, tmpArchive);
            if (!string.IsNullOrEmpty(bin.Sha256))
            {
                await using var fs = File.OpenRead(tmpArchive);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs));
                if (!hash.Equals(bin.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Download verification failed for {info.Name}.");
            }

            Directory.CreateDirectory(tmpDir);
            var urlPath = new Uri(bin.Archive).AbsolutePath;
            if (urlPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(tmpArchive, tmpDir, overwriteFiles: true);
            }
            else if (urlPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || urlPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            {
                await using var fs = File.OpenRead(tmpArchive);
                await using var gz = new GZipStream(fs, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gz, tmpDir, overwriteFiles: true);
            }
            else
            {
                var rel = CleanRelPath(bin.Cmd);
                var dest = Path.GetFullPath(Path.Combine(tmpDir, rel));
                if (!dest.StartsWith(Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Invalid binary path for {info.Name}.");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(tmpArchive, dest, overwrite: true);
            }

            if (ResolveBinaryPath(tmpDir, bin.Cmd) == null)
                throw new InvalidOperationException($"Couldn't find {Path.GetFileName(bin.Cmd)} inside {info.Name}'s download.");

            CommitCacheDir(agentDir, tmpDir, dir, info.Version);
        }
        finally
        {
            try { if (File.Exists(tmpArchive)) File.Delete(tmpArchive); } catch (IOException) { }
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    static async Task InstallNpm(AgentInfo info, NpxDist npx, Action<string> progress)
    {
        var node = FindNode() ?? throw new InvalidOperationException($"{info.Name} needs Node.js. Install it from nodejs.org, then try again.");
        var agentDir = Path.Combine(AgentCache, SafeSegment(info.Id));
        var dir = Path.Combine(agentDir, SafeSegment(info.Version));
        if (File.Exists(Path.Combine(dir, ".ready")) && ResolveNpmLaunch(dir, npx) != null) return;

        progress($"Installing {info.Name}…");
        Directory.CreateDirectory(agentDir);
        var tmpDir = Path.Combine(agentDir, $"npm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string[] npmArgs = ["install", "--prefix", tmpDir, "--no-audit", "--no-fund", "--loglevel=error", npx.Package];
            ProcessStartInfo start;
            if (node.NpmCli != null)
            {
                start = new ProcessStartInfo(node.NodeExe) { WorkingDirectory = tmpDir };
                start.ArgumentList.Add(node.NpmCli);
                foreach (var a in npmArgs) start.ArgumentList.Add(a);
            }
            else if (node.NpmCmd != null)
            {
                var cmdLine = string.Join(" ", new[] { node.NpmCmd }.Concat(npmArgs).Select(Quote));
                start = new ProcessStartInfo("cmd.exe", $"/d /s /c \"{cmdLine}\"") { WorkingDirectory = tmpDir };
            }
            else
            {
                throw new InvalidOperationException("Couldn't find npm next to Node.js.");
            }
            start.RedirectStandardOutput = start.RedirectStandardError = true;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;

            using var proc = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start npm.");
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new InvalidOperationException($"Timed out installing {info.Name}.");
            }
            var stderr = (await stderrTask).Trim();
            _ = await stdoutTask;
            if (proc.ExitCode != 0)
            {
                var lastLine = stderr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
                throw new InvalidOperationException($"Couldn't install {info.Name}: {lastLine ?? $"npm exited with code {proc.ExitCode}"}");
            }

            if (ResolveNpmLaunch(tmpDir, npx) == null)
                throw new InvalidOperationException($"Installed {info.Name}, but couldn't find its executable.");

            CommitCacheDir(agentDir, tmpDir, dir, info.Version);
        }
        finally
        {
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    static void CommitCacheDir(string agentDir, string tmpDir, string dir, string version)
    {
        File.WriteAllText(Path.Combine(tmpDir, ".ready"), version);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.Move(tmpDir, dir);

        foreach (var old in Directory.GetDirectories(agentDir))
        {
            if (Path.GetFullPath(old).Equals(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(old, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Resolve an installed npm package's runnable entry point directly (no npx, zero auto-download).</summary>
    static InstalledLaunch? ResolveNpmLaunch(string dir, NpxDist npx)
    {
        var pkgName = PackageName(npx.Package);
        var pkgDir = Path.Combine(dir, "node_modules", pkgName.Replace('/', Path.DirectorySeparatorChar));
        var pkgJsonPath = Path.Combine(pkgDir, "package.json");
        if (File.Exists(pkgJsonPath))
        {
            try
            {
                var pkg = JsonNode.Parse(File.ReadAllText(pkgJsonPath));
                string? binRel = null;
                if (pkg?["bin"] is JsonValue sv && sv.TryGetValue<string>(out var s)) binRel = s;
                else if (pkg?["bin"] is JsonObject obj)
                    binRel = obj.Select(kv => kv.Value is JsonValue v && v.TryGetValue<string>(out var b) ? b : null).FirstOrDefault(b => !string.IsNullOrEmpty(b));

                if (!string.IsNullOrEmpty(binRel))
                {
                    var target = Path.GetFullPath(Path.Combine(pkgDir, CleanRelPath(binRel)));
                    if (File.Exists(target))
                    {
                        if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                            target.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                            target.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                            return new InstalledLaunch(target, [], npx.Args, npx.Env);

                        var node = FindNode();
                        if (node?.NodeExe != null)
                            return new InstalledLaunch(node.NodeExe, [target], npx.Args, npx.Env);
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException) { }
        }

        var binDir = Path.Combine(dir, "node_modules", ".bin");
        if (Directory.Exists(binDir))
        {
            var cmd = Directory.EnumerateFiles(binDir, "*.cmd").FirstOrDefault();
            if (cmd != null) return new InstalledLaunch(cmd, [], npx.Args, npx.Env);
        }
        return null;
    }

    static string PackageName(string spec)
    {
        var at = spec.LastIndexOf('@');
        return at > 0 ? spec[..at] : spec;
    }

    static string CleanRelPath(string p)
    {
        var s = p.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        while (s.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) s = s[2..];
        return s.TrimStart(Path.DirectorySeparatorChar);
    }

    static string? ResolveBinaryPath(string root, string cmd)
    {
        var rootFull = Path.GetFullPath(root);
        var rel = CleanRelPath(cmd);
        var exact = Path.GetFullPath(Path.Combine(rootFull, rel));
        if (exact.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(exact))
            return exact;
        var fileName = Path.GetFileName(rel);
        if (string.IsNullOrEmpty(fileName)) return null;
        return Directory.EnumerateFiles(rootFull, fileName, SearchOption.AllDirectories).FirstOrDefault();
    }

    static string SafeSegment(string s) =>
        string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
}
