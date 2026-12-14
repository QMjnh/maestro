using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Maestro;

/// <summary>
/// Updates Maestro from its GitHub releases, the ones install.ps1 installs. A newer release's exe is downloaded next to
/// the running one and checked against the size and SHA-256 that GitHub lists for it. A running exe can't be
/// overwritten but it can be renamed, so the old one is moved aside, the new one takes its name, and it's started with
/// --after-update so it waits for this one to close. The old file is deleted on the next start.
/// </summary>
static partial class Updater
{
    const string Repo = "QMjnh/maestro";
    const string Asset = "Maestro-win-x64.exe";
    static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);

    sealed record Release(Version Version, string Page, string Url, long Size, string? Sha256);

    public static readonly Version Current = Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

    /// <summary>Only the published single-file exe replaces itself. A build from source has Maestro.dll beside it.</summary>
    static bool CanInstall => !File.Exists(Path.Combine(AppContext.BaseDirectory, "Maestro.dll"));

    /// <summary>Raised once the new exe is in place, for MainForm to restart into it.</summary>
    public static event Action<string>? Installed;

    static readonly Lock Gate = new();
    static Release? latest;
    static DateTime checkedAt;
    static Task? checking;
    static string phase = "idle"; // idle | downloading | restarting
    static double progress;
    static string? error;

    [GeneratedRegex(@"^v\.?")]
    private static partial Regex TagPrefix();

    static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    static string Show(Version v) => v.Revision > 0 ? v.ToString(4) : v.ToString(3);

    /// <summary>What the UI shows. Asks GitHub when <paramref name="force"/> is set or the last check is old.</summary>
    public static async Task<JsonObject> Status(bool force = false)
    {
        Task? check;
        lock (Gate)
        {
            if (checking == null && (force || DateTime.UtcNow - checkedAt > CheckEvery)) checking = Check();
            check = checking;
        }
        if (check != null)
        {
            try { await check; }
            catch (Exception e) when (!force) { Debug.WriteLine(e); } // a background check failing isn't worth a message
        }
        lock (Gate)
        {
            var available = latest != null && latest.Version > Current;
            return new JsonObject
            {
                ["current"] = Show(Current),
                ["latest"] = latest == null ? null : Show(latest.Version),
                ["available"] = available,
                ["canInstall"] = available && CanInstall,
                ["page"] = latest?.Page ?? $"https://github.com/{Repo}/releases/latest",
                ["phase"] = phase,
                ["progress"] = progress,
                ["error"] = error,
            };
        }
    }

    static async Task Check()
    {
        try
        {
            var json = await Net.GetJson($"https://api.github.com/repos/{Repo}/releases/latest",
                new Dictionary<string, string> { ["Accept"] = "application/vnd.github+json" });
            var tag = json.Str("tag_name") ?? "";
            if (!Version.TryParse(TagPrefix().Replace(tag, ""), out var version)) throw new UpstreamException($"GitHub's latest release has no version ({tag})");
            var asset = (json["assets"] as JsonArray ?? []).FirstOrDefault(a => a.Str("name") == Asset);
            if (asset?.Str("browser_download_url") is not { } url) throw new UpstreamException($"GitHub's latest release has no {Asset}");
            var digest = asset.Str("digest");
            var release = new Release(Normalize(version), json.Str("html_url") ?? "", url, asset.Num("size") ?? 0,
                digest?.StartsWith("sha256:") == true ? digest["sha256:".Length..] : null);
            lock (Gate) latest = release;
        }
        finally
        {
            lock (Gate) (checking, checkedAt) = (null, DateTime.UtcNow);
        }
    }

    /// <summary>Downloads the newer release and swaps it in. Progress shows in <see cref="Status"/>.</summary>
    public static void Install()
    {
        Release release;
        lock (Gate)
        {
            if (phase != "idle") return;
            if (latest == null || latest.Version <= Current) throw new AppException("no_update", "There's no newer version to install.");
            if (!CanInstall) throw new AppException("source_build", "This copy of Maestro was built from source, so it can't update itself.");
            release = latest;
            (phase, progress, error) = ("downloading", 0, null);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var exe = Swap(await Download(release));
                lock (Gate) phase = "restarting";
                UpdateAppsEntry(exe, release.Version);
                Installed?.Invoke(exe);
            }
            catch (Exception e)
            {
                lock (Gate) (phase, error) = ("idle", e is UnauthorizedAccessException
                    ? $"Maestro can't write to {AppContext.BaseDirectory.TrimEnd('\\')}. Download the new version from GitHub instead."
                    : e.Message);
            }
        });
    }

    static async Task<string> Download(Release release)
    {
        var path = Environment.ProcessPath! + ".download";
        try
        {
            await Net.DownloadFile(release.Url, path, done => { lock (Gate) progress = release.Size > 0 ? Math.Min(1, (double)done / release.Size) : 0; });
            var size = new FileInfo(path).Length;
            if (release.Size > 0 && size != release.Size)
                throw new UpstreamException($"The download is {size:N0} bytes, but GitHub lists {release.Size:N0}. Try again.");
            if (release.Sha256 != null)
            {
                await using var file = File.OpenRead(path);
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
                if (!hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpstreamException("The download doesn't match the checksum GitHub lists for it. Try again.");
            }
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Moves the running exe aside and the download into its place. Returns the exe's path.</summary>
    static string Swap(string download)
    {
        var exe = Environment.ProcessPath!;
        // Named per process: an older one may still be held open by a `maestro mcp` that hasn't exited yet.
        var old = $"{exe}.{Environment.ProcessId}.old";
        File.Move(exe, old, overwrite: true);
        try { File.Move(download, exe); }
        catch
        {
            File.Move(old, exe);
            throw;
        }
        return exe;
    }

    /// <summary>Keeps the version in Settings › Apps right when install.ps1 installed this copy.</summary>
    static void UpdateAppsEntry(string exe, Version version)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Maestro", writable: true);
            if (key?.GetValue("InstallLocation") is string dir &&
                string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase))
                key.SetValue("DisplayVersion", Show(version));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    /// <summary>Started by an update: waits for the copy it replaces to close, so it can be the one Maestro.</summary>
    public static void WaitForPrevious(string[] args)
    {
        if (args is not ["--after-update", var pid] || !int.TryParse(pid, out var id)) return;
        try
        {
            using var previous = Process.GetProcessById(id);
            previous.WaitForExit(TimeSpan.FromSeconds(60));
        }
        catch (ArgumentException) { } // already gone
    }

    /// <summary>Deletes what an update left behind.</summary>
    public static void CleanUp()
    {
        if (Environment.ProcessPath is not { } exe) return;
        foreach (var leftover in Directory.EnumerateFiles(Path.GetDirectoryName(exe)!, Path.GetFileName(exe) + ".*")
                     .Where(f => f.EndsWith(".old") || f.EndsWith(".download")))
        {
            try { File.Delete(leftover); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still running: next time
        }
    }
}
