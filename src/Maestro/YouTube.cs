using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Maestro;

/// <summary>YouTube links, search and playlists, read from YouTube's own pages.</summary>
static partial class YouTube
{
    static readonly Dictionary<string, string> ConsentCookie = new() { ["Cookie"] = "SOCS=CAI; CONSENT=YES+1" }; // skip the EU consent wall

    [GeneratedRegex(@"var ytInitialData = (\{.*?\});</script>", RegexOptions.Singleline)]
    private static partial Regex InitialData();

    [GeneratedRegex(@"^/(?:shorts|embed|live|v)/([\w-]{11})")]
    private static partial Regex VideoPath();

    [GeneratedRegex(@"^[\w-]{11}$")]
    private static partial Regex VideoId();

    // The embed page's verdict, inside a JSON string: \"previewPlayabilityStatus\":{\"status\":\"OK\",\"playableInEmbed\":true
    [GeneratedRegex(@"previewPlayabilityStatus\\?"":\{\\?""status\\?"":\\?""OK\\?"",\\?""playableInEmbed\\?"":true")]
    private static partial Regex PlayableInEmbed();

    static string Thumb(string id) => $"https://i.ytimg.com/vi/{id}/hqdefault.jpg";
    static string Clean(string artist) => artist.EndsWith(" - Topic") ? artist[..^8] : artist;

    public enum Kind { Video, Playlist }

    /// <summary>Parse any YouTube / YouTube Music URL.</summary>
    public static (Kind Kind, string Id)? ParseUrl(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var url)) return null;
        var host = url.Host.ToLowerInvariant();
        bool isYt = host == "youtube.com" || host.EndsWith(".youtube.com") || host == "youtu.be" || host.EndsWith(".youtu.be")
                    || host == "youtube-nocookie.com" || host.EndsWith(".youtube-nocookie.com");
        if (!isYt) return null;

        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        var list = query["list"];
        var video = query["v"];
        if (video == null && host.EndsWith("youtu.be")) video = url.AbsolutePath.TrimStart('/').Split('/')[0];
        if (video == null && VideoPath().Match(url.AbsolutePath) is { Success: true } m) video = m.Groups[1].Value;

        // A plain playlist link imports the playlist; "watch?v=..&list=.." is just the video.
        if (list != null && (video == null || url.AbsolutePath == "/playlist")) return (Kind.Playlist, list);
        if (video != null && VideoId().IsMatch(video)) return (Kind.Video, video);
        return null;
    }

    // ---- search ---------------------------------------------------------------

    public static async Task<List<Track>> Search(string q)
    {
        var html = await Net.GetText("https://www.youtube.com/results?sp=EgIQAQ%253D%253D&search_query=" + Uri.EscapeDataString(q), ConsentCookie);
        var data = Net.ExtractJson(html, InitialData()) ?? throw new UpstreamException("Could not read YouTube search results (page format changed?)");
        return Net.FindAll(data, "videoRenderer")
            .Where(v => v.Str("videoId") != null && v["lengthText"] != null) // drop live streams
            .Take(25)
            .Select(v =>
            {
                var id = v.Str("videoId")!;
                var title = string.Concat((v.At("title.runs") as JsonArray ?? []).Select(r => r.Str("text")));
                return new Track("youtube", id, title, v.Str("ownerText.runs.0.text") ?? "", Thumb(id), Net.ClockToMs(v.Str("lengthText.simpleText")));
            })
            .ToList();
    }

    /// <summary>Playlists matching a search. YouTube's auto-generated Mixes ("RD...") are left out because they can't be imported.</summary>
    public static async Task<List<PlaylistCard>> SearchPlaylists(string q)
    {
        var html = await Net.GetText("https://www.youtube.com/results?sp=EgIQAw%253D%253D&search_query=" + Uri.EscapeDataString(q), ConsentCookie);
        var data = Net.ExtractJson(html, InitialData()) ?? throw new UpstreamException("Could not read YouTube search results (page format changed?)");
        return Net.FindAll(data, "lockupViewModel")
            .Where(l => l.Str("contentType") == "LOCKUP_CONTENT_TYPE_PLAYLIST" && l.Str("contentId") is { } id && !id.StartsWith("RD", StringComparison.Ordinal))
            .Take(12)
            .Select(l =>
            {
                var id = l.Str("contentId")!;
                var meta = l.At("metadata.lockupMetadataViewModel");
                return new PlaylistCard("youtube", id, meta.Str("title.content") ?? "YouTube playlist",
                    meta.Str("metadata.contentMetadataViewModel.metadataRows.0.metadataParts.0.text.content") ?? "",
                    l.Str("contentImage.collectionThumbnailViewModel.primaryThumbnail.thumbnailViewModel.image.sources.0.url") ?? "",
                    "https://www.youtube.com/playlist?list=" + id);
            })
            .ToList();
    }

    // ---- recommendations ------------------------------------------------------

    const string TopSongsChart = "PL4fGSI1pDJn6puJdseH2Rt9sMvt9E2M4i"; // YouTube Music's "Top 100 Songs Global"

    public static async Task<List<Track>> Chart() => (await Playlist(TopSongsChart)).Items.Take(30).ToList();

    /// <summary>The YouTube "Mix" for a video (what YouTube autoplays after it), without the video itself.</summary>
    public static async Task<List<Track>> Mix(string id)
    {
        var body = new JsonObject
        {
            ["context"] = new JsonObject { ["client"] = new JsonObject { ["clientName"] = "WEB", ["clientVersion"] = "2.20251101.00.00", ["hl"] = "en", ["gl"] = "US" } },
            ["videoId"] = id,
            ["playlistId"] = "RD" + id,
        };
        var data = await Net.PostJson("https://www.youtube.com/youtubei/v1/next?prettyPrint=false", body, ConsentCookie);
        return Net.FindAll(data.At("contents.twoColumnWatchNextResults.playlist"), "playlistPanelVideoRenderer")
            .Where(v => v.Str("videoId") is { } vid && vid != id && v["lengthText"] != null)
            .Select(v =>
            {
                var vid = v.Str("videoId")!;
                return new Track("youtube", vid, v.Str("title.simpleText") ?? "", Clean(v.Str("shortBylineText.runs.0.text") ?? ""),
                    Thumb(vid), Net.ClockToMs(v.Str("lengthText.simpleText")));
            })
            .ToList();
    }

    // ---- embedding ------------------------------------------------------------

    /// <summary>
    /// Other uploads of the same recording that YouTube lets other apps play, best first. For videos whose owner blocks
    /// embedding (or that were taken down). "Same recording" means the same length to within 3 s, so covers and live
    /// versions that turn up in the search are left out; with no length to compare against, nothing is offered.
    /// </summary>
    public static async Task<List<Track>> EmbeddableCopies(string id, string title, string artist, long? durationMs)
    {
        var results = await Search($"{title} {artist}".Trim());
        if ((durationMs ?? results.FirstOrDefault(t => t.Id == id)?.Duration) is not { } want) return [];
        var candidates = results.Where(t => t.Id != id && t.Duration is { } d && Math.Abs(d - want) <= 3000).Take(5).ToList();
        var ok = await Task.WhenAll(candidates.Select(t => Embeddable(t.Id)));
        return candidates.Where((_, i) => ok[i]).ToList();
    }

    static async Task<bool> Embeddable(string id)
    {
        try
        {
            var headers = new Dictionary<string, string>(ConsentCookie) { ["Referer"] = "https://maestro.app/" };
            return PlayableInEmbed().IsMatch(await Net.GetText("https://www.youtube.com/embed/" + id, headers));
        }
        catch (Exception e) when (e is UpstreamException or HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    // ---- link resolution ------------------------------------------------------

    public static async Task<Track> Video(string id)
    {
        try
        {
            var o = await Net.GetJson("https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString("https://www.youtube.com/watch?v=" + id));
            return new Track("youtube", id, o.Str("title") ?? "", Clean(o.Str("author_name") ?? ""), Thumb(id), null);
        }
        catch (UpstreamException)
        {
            // Private / embed-disabled videos have no oEmbed; still let the user try.
            return new Track("youtube", id, $"YouTube video {id}", "", Thumb(id), null);
        }
    }

    public static async Task<(string Title, List<Track> Items)> Playlist(string id)
    {
        var html = await Net.GetText("https://www.youtube.com/playlist?list=" + Uri.EscapeDataString(id), ConsentCookie);
        var data = Net.ExtractJson(html, InitialData()) ?? throw new UpstreamException("Could not read that YouTube playlist (is it private?)");
        var title = data.Str("metadata.playlistMetadataRenderer.title") ?? "YouTube playlist";
        var items = new List<Track>();

        // Old layout
        foreach (var v in Net.FindAll(data, "playlistVideoRenderer"))
        {
            if (v.Str("videoId") is not { } vid) continue;
            var t = string.Concat((v.At("title.runs") as JsonArray ?? []).Select(r => r.Str("text")));
            var secs = long.TryParse(v.Str("lengthSeconds"), out var s) ? s * 1000 : (long?)null;
            items.Add(new Track("youtube", vid, t, v.Str("shortBylineText.runs.0.text") ?? "", Thumb(vid), secs));
        }
        // New "lockup" layout
        foreach (var l in Net.FindAll(data, "lockupViewModel"))
        {
            if (l.Str("contentType") != "LOCKUP_CONTENT_TYPE_VIDEO" || l.Str("contentId") is not { } vid) continue;
            var meta = l.At("metadata.lockupMetadataViewModel");
            var badge = Net.FindAll(l["contentImage"], "thumbnailBadgeViewModel").FirstOrDefault();
            items.Add(new Track("youtube", vid, meta.Str("title.content") ?? "",
                meta.Str("metadata.contentMetadataViewModel.metadataRows.0.metadataParts.0.text.content") ?? "",
                Thumb(vid), Net.ClockToMs(badge.Str("text"))));
        }
        return (title, items);
    }
}
