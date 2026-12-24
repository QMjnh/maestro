using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maestro;

/// <summary>A playable song from any source — the shape the UI works with.</summary>
record Track(string Source, string Id, string Title, string Artist, string Art, long? Duration, string? Url = null);

record Playlist(string Id, string Name, List<Track> Items, long UpdatedAt, long CreatedAt);

/// <summary>A playlist on another service, shown as a home page card. Opening it resolves <c>Url</c> like a pasted link.</summary>
record PlaylistCard(string Source, string Id, string Title, string Subtitle, string Art, string Url);

/// <summary>Settings, playlists, and favorites, stored as JSON in %APPDATA%\Maestro.</summary>
static class Store
{
    /// <summary>Only the tests change this, so they never touch the user's own files.</summary>
    public static string Dir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Maestro");
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    static readonly Lock Gate = new();
    const string Mask = "••••••••";

    static Store() => Directory.CreateDirectory(Dir);

    /// <summary>
    /// A saved file, or <paramref name="fallback"/> if there isn't one. A file that won't parse is set aside as
    /// name.corrupt-(time) and the copy from before the last save (name.bak) is used instead, so the next save can't
    /// write an empty list over the user's playlists. A file that can't be opened throws for the same reason.
    /// </summary>
    static T Read<T>(string name, T fallback)
    {
        var path = Path.Combine(Dir, name);
        try { return Parse<T>(path) ?? fallback; }
        catch (FileNotFoundException) { return fallback; }
        catch (JsonException)
        {
            File.Move(path, $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (!File.Exists(path + ".bak")) return fallback;
            File.Copy(path + ".bak", path);
            try { return Parse<T>(path) ?? fallback; }
            catch (JsonException)
            {
                File.Delete(path); // only a copy: the bad .bak stays for a look
                return fallback;
            }
        }
    }

    static T? Parse<T>(string path)
    {
        // Antivirus and backup tools can hold a file open for a moment.
        for (var attempt = 1; ; attempt++)
        {
            try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
            catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException) && attempt < 5)
            {
                Thread.Sleep(100);
            }
        }
    }

    static void Write<T>(string name, T value)
    {
        var path = Path.Combine(Dir, name);
        var tmp = path + ".tmp";
        // On disk before it replaces the old file, so a power cut can't leave a half-written one in its place.
        using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, value, Json);
            file.Flush(flushToDisk: true);
        }
        // The file it replaces becomes name.bak, which Read falls back to.
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
        else File.Move(tmp, path);
    }

    // ---- settings ------------------------------------------------------------

    public sealed class Settings
    {
        public string YoutubeApiKey { get; set; } = "";
        public string SpotifyExePath { get; set; } = "";
        /// <summary>Keep Spotify's own window out of sight; Maestro is the only window you use.</summary>
        public bool HideSpotify { get; set; } = true;
        /// <summary>Quit Spotify on exit — only if Maestro was the one that started it.</summary>
        public bool CloseSpotifyOnExit { get; set; } = true;
        public WindowPlacement? Window { get; set; }
        /// <summary>What the Agent panel's agent may do: minimal, recommended, full, or custom (AgentAccess.cs).</summary>
        public string AgentAccess { get; set; } = "recommended";
        /// <summary>The capabilities picked for the custom level.</summary>
        public List<string> AgentCustom { get; set; } = ["web", "subagents", "images"];
        /// <summary>Internal: Maestro turned off Spotify's own Windows media overlay while running, so restore it on exit.</summary>
        public bool RestoreSpotifyMediaOverlay { get; set; }
    }

    public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

    static Settings? settings; // cached: read every second by the Spotify window check

    public static Settings GetSettings()
    {
        lock (Gate)
        {
            try { return settings ??= Read("settings.json", new Settings()); }
            catch (IOException) { return new Settings(); } // locked: defaults for now, and try again next time
        }
    }

    public static void SaveSettings(Settings s)
    {
        lock (Gate)
        {
            Write("settings.json", s);
            settings = s;
        }
    }

    /// <summary>Settings as shown to the UI: the API key is reduced to "is set".</summary>
    public static JsonObject PublicSettings()
    {
        var s = GetSettings();
        return new JsonObject
        {
            ["youtubeApiKey"] = s.YoutubeApiKey.Length > 0 ? Mask : "",
            ["spotifyExePath"] = s.SpotifyExePath,
            ["hideSpotify"] = s.HideSpotify,
            ["closeSpotifyOnExit"] = s.CloseSpotifyOnExit,
        };
    }

    public static JsonObject UpdateSettings(JsonNode? patch)
    {
        lock (Gate)
        {
            var s = GetSettings();
            if (patch.Str("youtubeApiKey") is { } key && key != Mask) s.YoutubeApiKey = key.Trim();
            if (patch.Str("spotifyExePath") is { } exe) s.SpotifyExePath = exe.Trim();
            if (patch?["hideSpotify"] is JsonValue h && h.TryGetValue<bool>(out var hide)) s.HideSpotify = hide;
            if (patch?["closeSpotifyOnExit"] is JsonValue c && c.TryGetValue<bool>(out var close)) s.CloseSpotifyOnExit = close;
            SaveSettings(s);
        }
        return PublicSettings();
    }

    public static void SetRestoreSpotifyMediaOverlay(bool value)
    {
        lock (Gate)
        {
            var s = GetSettings();
            if (s.RestoreSpotifyMediaOverlay == value) return;
            s.RestoreSpotifyMediaOverlay = value;
            SaveSettings(s);
        }
    }

    // ---- playlists -----------------------------------------------------------

    public static List<Playlist> ListPlaylists()
    {
        lock (Gate) return Read("playlists.json", new List<Playlist>());
    }

    public static Playlist SavePlaylist(JsonNode? body)
    {
        lock (Gate)
        {
            var all = ListPlaylists();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var id = body.Str("id") is { Length: > 0 } given ? given : Guid.NewGuid().ToString();
            var name = body.Str("name") is { Length: > 0 } n ? n[..Math.Min(n.Length, 200)] : "Untitled playlist";
            var items = (body?["items"] as JsonArray ?? [])
                .Select(CleanTrack)
                .OfType<Track>()
                .ToList();
            var idx = all.FindIndex(p => p.Id == id);
            var entry = new Playlist(id, name, items, now, idx >= 0 ? all[idx].CreatedAt : now);
            if (idx >= 0) all[idx] = entry;
            else all.Add(entry);
            Write("playlists.json", all);
            return entry;
        }
    }

    public static void DeletePlaylist(string id)
    {
        lock (Gate) Write("playlists.json", ListPlaylists().Where(p => p.Id != id).ToList());
    }

    // ---- favorites -----------------------------------------------------------

    public static List<Track> ListFavorites()
    {
        lock (Gate) return Read("favorites.json", new List<Track>());
    }

    public static List<Track> SetFavorite(JsonNode? item, bool favorite)
    {
        var track = CleanTrack(item) ?? throw new ArgumentException("A track is required");
        lock (Gate)
        {
            var all = ListFavorites();
            var index = all.FindIndex(t => t.Source == track.Source && t.Id == track.Id);
            if (favorite)
            {
                if (index >= 0) all[index] = track;
                else all.Insert(0, track);
            }
            else all.RemoveAll(t => t.Source == track.Source && t.Id == track.Id);
            Write("favorites.json", all);
            return all;
        }
    }

    // ---- player state and listening history ----------------------------------------------

    // Saved by the UI as it is: "player" is the queue and player options (state.js), "listens" the listening history (home.js).
    static readonly string[] PageData = ["player", "listens"];

    /// <summary>The UI's saved data, as a script that sets window.maestroSaved before the UI's own run.</summary>
    public static string PageDataScript()
    {
        var saved = new JsonObject();
        foreach (var key in PageData)
        {
            try { lock (Gate) saved[key] = Read<JsonNode?>(key + ".json", null); }
            catch (IOException) { } // can't open it: start empty this time, the file stays as it is
        }
        return $"window.maestroSaved = {saved.ToJsonString()};";
    }

    public static void SavePageData(string key, JsonNode? value)
    {
        if (!PageData.Contains(key)) throw new KeyNotFoundException($"No saved data called {key}");
        lock (Gate) Write(key + ".json", value);
    }

    static Track? CleanTrack(JsonNode? n)
    {
        if (n.Str("id") is not { Length: > 0 } id) return null;
        var source = n.Str("source") switch
        {
            "spotify" => "spotify",
            "soundcloud" => "soundcloud",
            _ => "youtube",
        };
        return new Track(source, id, n.Str("title") ?? "", n.Str("artist") ?? "", n.Str("art") ?? "", n.Num("duration"), n.Str("url"));
    }
}
