using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maestro;

/// <summary>
/// The UI's backend. The page calls fetch('/api/...') as before; MainForm intercepts those
/// requests inside WebView2 and hands them here, so there is no local server or port.
/// </summary>
sealed class Api(SpotifyApp spotify, AgentChat chat)
{
    sealed class BadRequest(string message) : Exception(message);

    readonly Radio radio = new(spotify);

    public async Task<(int Status, string Json)> Handle(string method, Uri url, string body)
    {
        try
        {
            var result = await Route(method, url.AbsolutePath, System.Web.HttpUtility.ParseQueryString(url.Query), body);
            return (200, JsonSerializer.Serialize(result, Store.Json));
        }
        catch (Exception e)
        {
            var (status, code) = e switch
            {
                AppException a => (409, a.Code),
                BadRequest or ArgumentException => (400, null),
                KeyNotFoundException => (404, null),
                _ => (502, null), // other websites failing, network errors, Spotify-side errors
            };
            return (status, new JsonObject { ["error"] = e.Message, ["code"] = code }.ToJsonString());
        }
    }

    async Task<object?> Route(string method, string path, System.Collections.Specialized.NameValueCollection query, string body)
    {
        var settings = Store.GetSettings();
        JsonNode? Body() => body.Length > 0 ? JsonNode.Parse(body) : null;

        switch (method, path)
        {
            case ("GET", "/api/status"):
                return new JsonObject
                {
                    ["platform"] = "win32",
                    ["spotify"] = await spotify.Status(settings.SpotifyExePath),
                    ["youtubeApi"] = settings.YoutubeApiKey.Length > 0,
                };

            case ("GET", "/api/search"):
            {
                var q = (query["q"] ?? "").Trim();
                if (q.Length == 0) return new { items = Array.Empty<Track>() };
                if (query["source"] == "spotify")
                {
                    await spotify.Ensure(settings.SpotifyExePath);
                    return new JsonObject { ["items"] = await spotify.Call("search", q, 25) };
                }
                if (query["source"] == "youtube") return new { items = await YouTube.Search(q, settings.YoutubeApiKey) };
                if (query["source"] == "soundcloud") return new { items = await SoundCloud.Search(q) };
                throw new BadRequest("source must be spotify, youtube, or soundcloud");
            }

            // Stand-ins for a YouTube video that won't play inside the app.
            case ("GET", "/api/youtube/copies"):
            {
                var id = query["id"] ?? "";
                if (id.Length == 0) throw new BadRequest("id is required");
                var duration = long.TryParse(query["duration"], out var ms) && ms > 0 ? ms : (long?)null;
                return new { items = await YouTube.EmbeddableCopies(id, query["title"] ?? "", query["artist"] ?? "", duration, settings.YoutubeApiKey) };
            }

            // Recommendations to keep playing after the queue runs out.
            case ("GET", "/api/radio"):
            {
                var source = query["source"];
                var id = query["id"] ?? "";
                if (source is not ("spotify" or "youtube" or "soundcloud") || id.Length == 0) throw new BadRequest("source and id are required");
                var items = await radio.For(source, id, query["title"] ?? "", query["artist"] ?? "", query["mix"] == "both", settings);
                return new { items };
            }

            // Home page shelves. These load without being asked, so none of them may start Spotify.
            case ("GET", "/api/home/radio"):
            {
                var source = query["source"];
                var id = query["id"] ?? "";
                if (source is not ("spotify" or "youtube" or "soundcloud") || id.Length == 0) throw new BadRequest("source and id are required");
                return new { lists = await radio.ForHome(source, id, query["title"] ?? "", query["artist"] ?? "", settings) };
            }

            case ("GET", "/api/home/spotify"):
                try
                {
                    return new { connected = true, items = await spotify.Call("home") };
                }
                catch (AppException e) when (e.Code == "NOT_CONNECTED")
                {
                    return new { connected = false, items = (JsonNode?)new JsonArray() };
                }

            case ("GET", "/api/home/chart"):
                return new { items = await YouTube.Chart(settings.YoutubeApiKey) };

            case ("GET", "/api/home/featured"):
                return new { items = await SpotifyLinks.Featured() };

            case ("GET", "/api/home/playlists"):
                return new { items = await Radio.PlaylistsLike(query["q"] ?? "") };

            // Turn a pasted link into playable items.
            case ("POST", "/api/resolve"):
            {
                var url = Body().Str("url") ?? "";
                if (SpotifyLinks.ParseUrl(url) is { } sp)
                {
                    try
                    {
                        var (title, items, truncated) = await SpotifyLinks.Resolve(sp.Kind, sp.Id);
                        return new { title, items, truncated };
                    }
                    // Private lists like "Your Top Songs" have no public page, but the signed-in app can read them.
                    catch (UpstreamException) when (sp.Kind == "playlist")
                    {
                        return await spotify.Call("contents", "spotify:playlist:" + sp.Id);
                    }
                }
                if (YouTube.ParseUrl(url) is { } yt)
                {
                    if (yt.Kind == YouTube.Kind.Video)
                    {
                        var item = await YouTube.Video(yt.Id, settings.YoutubeApiKey);
                        return new { title = item.Title, items = new[] { item } };
                    }
                    var (title, items) = await YouTube.Playlist(yt.Id, settings.YoutubeApiKey);
                    return new { title, items };
                }
                if (SoundCloud.IsUrl(url))
                {
                    var (title, items, truncated) = await SoundCloud.Resolve(url);
                    return new { title, items, truncated };
                }
                throw new BadRequest("That doesn't look like a Spotify, YouTube, or SoundCloud link.");
            }

            // Polled while a Spotify track is playing; never launches Spotify by itself.
            case ("GET", "/api/spotify/state"):
                try
                {
                    var state = (await spotify.Call("state"))?.AsObject() ?? [];
                    state["connected"] = true;
                    return state;
                }
                catch (AppException e) when (e.Code == "NOT_CONNECTED")
                {
                    return new { connected = false };
                }

            case ("POST", "/api/spotify/play"):
            {
                var b = Body();
                var id = b.Str("id") ?? "";
                if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9]{22}$")) throw new BadRequest("Bad track id");
                double? vol = b?["volume"] is JsonValue v && v.TryGetValue<double>(out var vd) ? vd : null;
                return await spotify.PlayTrack(settings.SpotifyExePath, "spotify:track:" + id, vol);
            }

            case ("POST", "/api/spotify/control"):
            {
                var b = Body();
                var value = b?["value"] is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : 0;
                var id = b.Str("id") ?? "";
                // The track to load again if Spotify has dropped it.
                var uri = System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9]{22}$") ? "spotify:track:" + id : null;
                var quiet = b?["quiet"]?.GetValue<bool>() == true;
                var onlyIfHidden = b?["onlyIfHidden"]?.GetValue<bool>() == true;
                return b.Str("action") switch
                {
                    "pause" => new { ok = await spotify.Pause(quiet, onlyIfHidden) },
                    "resume" => new { ok = await spotify.Resume(uri, value) },
                    "seek" => new { ok = await spotify.Seek(value, uri) },
                    "volume" => new { ok = await spotify.Call("setVolume", Math.Clamp(value, 0, 1)) },
                    _ => throw new BadRequest("Unknown action"),
                };
            }

            // Restart Spotify with Maestro support (only ever on the user's request).
            case ("POST", "/api/spotify/restart"):
                await spotify.Restart(settings.SpotifyExePath);
                return await spotify.Status(settings.SpotifyExePath);

            // Bring Spotify's window up so the user can log in.
            case ("POST", "/api/spotify/show"):
                spotify.ShowForLogin();
                return new { ok = true };

            case ("POST", "/api/spotify/autostart"):
                return SpotifyApp.SetAutostart(Body()?["enable"]?.GetValue<bool>() == true);

            case ("GET", "/api/settings"):
                return Store.PublicSettings();

            case ("PUT", "/api/settings"):
            {
                var updated = Store.UpdateSettings(Body());
                spotify.ApplyWindowSetting();
                return updated;
            }

            // Maestro's own updates from GitHub releases (Updater.cs).
            case ("GET", "/api/update"):
                return await Updater.Status(force: query["check"] == "1");

            case ("POST", "/api/update"):
                Updater.Install();
                return await Updater.Status();

            // The Agent panel (AgentChat.cs). Replies stream back as {chat: event} web messages.
            case ("GET", "/api/chat"):
                return await chat.List();

            case ("POST", "/api/chat/connect"):
            {
                var b = Body();
                return await chat.Connect(b.Str("agent") ?? throw new BadRequest("agent is required"), b.Str("sessionId"));
            }

            case ("POST", "/api/chat/install"):
                return await chat.Install(Body().Str("agent") ?? throw new BadRequest("agent is required"));

            case ("POST", "/api/chat/new"):
                return await chat.NewChat();

            case ("POST", "/api/chat/prompt"):
            {
                var b = Body();
                var text = b.Str("text")?.Trim();
                if (string.IsNullOrEmpty(text)) throw new BadRequest("text is required");
                chat.Prompt(text, b.Str("handoff"));
                return new { ok = true };
            }

            case ("POST", "/api/chat/cancel"):
                await chat.Cancel();
                return new { ok = true };

            case ("POST", "/api/chat/option"):
            {
                var b = Body();
                return await chat.SetOption(b.Str("configId") ?? throw new BadRequest("configId is required"), b?["value"]);
            }

            case ("POST", "/api/chat/access"):
            {
                var b = Body();
                var custom = (b?["custom"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").ToList();
                return await chat.SetAccess(b.Str("level") ?? throw new BadRequest("level is required"), custom);
            }

            case ("POST", "/api/chat/signin"):
                return await chat.SignIn(Body().Str("methodId") ?? throw new BadRequest("methodId is required"));

            case ("GET", "/api/playlists"):
                return Store.ListPlaylists();

            case ("GET", "/api/favorites"):
                return Store.ListFavorites();

            case ("PUT", "/api/favorites"):
            {
                var b = Body();
                if (b?["item"].Str("id") is not { Length: > 0 } ||
                    b?["item"].Str("source") is not ("spotify" or "youtube" or "soundcloud") ||
                    b?["favorite"] is not JsonValue flag || !flag.TryGetValue<bool>(out var favorite))
                    throw new BadRequest("item with source and id, and a favorite boolean are required");
                return Store.SetFavorite(b["item"], favorite);
            }

            case ("POST", "/api/playlists"):
                return Store.SavePlaylist(Body());

            case ("DELETE", _) when path.StartsWith("/api/playlists/"):
                Store.DeletePlaylist(path["/api/playlists/".Length..]);
                return new { ok = true };

            // The queue and listening history (state.js, home.js). They load through saved.js (MainForm).
            case ("PUT", _) when path.StartsWith("/api/saved/"):
                Store.SavePageData(path["/api/saved/".Length..], Body());
                return new { ok = true };
        }
        throw new KeyNotFoundException("Not found");
    }
}
