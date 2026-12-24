using System.Text.Json.Nodes;

namespace Maestro.Tests;

[Collection("Store")]
public sealed class StoreTests : IDisposable
{
    readonly TempStore temp = new();

    public void Dispose() => temp.Dispose();

    static JsonObject Song(string id, string source = "spotify") => new() { ["source"] = source, ["id"] = id, ["title"] = "Song " + id };

    static JsonObject Playlist(string name, params string[] songs) =>
        new() { ["name"] = name, ["items"] = new JsonArray([.. songs.Select(s => (JsonNode)Song(s))]) };

    string PathOf(string name) => Path.Combine(temp.Dir, name);

    [Fact]
    public void PlaylistsAreSavedChangedAndDeleted()
    {
        var made = Store.SavePlaylist(Playlist("Mix", "a", "b"));
        var changed = Playlist("Renamed", "b");
        changed["id"] = made.Id;
        Store.SavePlaylist(changed);

        var saved = Assert.Single(Store.ListPlaylists());
        Assert.Equal("Renamed", saved.Name);
        Assert.Equal(["b"], saved.Items.Select(t => t.Id));
        Assert.Equal(made.CreatedAt, saved.CreatedAt);

        Store.DeletePlaylist(made.Id);
        Assert.Empty(Store.ListPlaylists());
    }

    [Fact]
    public void ABrokenFileIsSetAsideAndTheBackupUsed()
    {
        Store.SavePlaylist(Playlist("First", "a"));
        Store.SavePlaylist(Playlist("Second", "b")); // the file from before this save is the backup
        File.WriteAllText(PathOf("playlists.json"), "[{ half a fi");

        Assert.Equal(["First"], Store.ListPlaylists().Select(p => p.Name));
        Assert.Equal("[{ half a fi", File.ReadAllText(Assert.Single(Directory.GetFiles(temp.Dir, "playlists.json.corrupt-*"))));
    }

    [Fact]
    public void ABrokenFileWithoutABackupReadsAsEmptyAndIsKept()
    {
        File.WriteAllText(PathOf("favorites.json"), "not json");
        Assert.Empty(Store.ListFavorites());
        Assert.Single(Directory.GetFiles(temp.Dir, "favorites.json.corrupt-*"));
    }

    [Fact]
    public void AFavoriteIsListedOnceNewestFirst()
    {
        Store.SetFavorite(Song("a"), true);
        Store.SetFavorite(Song("b"), true);
        Store.SetFavorite(Song("a"), true);
        Store.SetFavorite(Song("a", "youtube"), true); // same id, another service
        Assert.Equal(["youtube:a", "spotify:b", "spotify:a"], Store.ListFavorites().Select(t => $"{t.Source}:{t.Id}"));

        Store.SetFavorite(Song("a"), false);
        Assert.Equal(["youtube:a", "spotify:b"], Store.ListFavorites().Select(t => $"{t.Source}:{t.Id}"));
    }

    [Fact]
    public void TheApiKeyIsNeverShownAndSurvivesASave()
    {
        Store.SaveSettings(new Store.Settings());
        var shown = Store.UpdateSettings(new JsonObject { ["youtubeApiKey"] = "secret-key" });
        Assert.DoesNotContain("secret-key", shown.ToJsonString());

        Store.UpdateSettings(new JsonObject { ["youtubeApiKey"] = shown["youtubeApiKey"]!.DeepClone(), ["hideSpotify"] = false });
        Assert.Equal("secret-key", Store.GetSettings().YoutubeApiKey);
        Assert.False(Store.GetSettings().HideSpotify);
    }

    [Fact]
    public void ThePageCanOnlySaveItsOwnData()
    {
        Store.SavePageData("player", new JsonObject { ["index"] = 3 });
        Assert.Contains("\"index\":3", Store.PageDataScript());
        Assert.Throws<KeyNotFoundException>(() => Store.SavePageData("settings", new JsonObject()));
        Assert.Throws<KeyNotFoundException>(() => Store.SavePageData("../settings", new JsonObject()));
    }
}
