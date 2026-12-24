namespace Maestro.Tests;

public sealed class LinkTests
{
    const string SpotifyId = "4uLU6hMCjMI75M1A2tKUQC";

    [Theory]
    [InlineData("spotify:track:" + SpotifyId, "track")]
    [InlineData("https://open.spotify.com/album/" + SpotifyId + "?si=x", "album")]
    [InlineData(" https://open.spotify.com/intl-de/playlist/" + SpotifyId + " ", "playlist")]
    public void Spotify(string link, string kind) => Assert.Equal((kind, SpotifyId), SpotifyLinks.ParseUrl(link));

    [Theory]
    [InlineData("https://open.spotify.com/artist/" + SpotifyId)]
    [InlineData("https://notspotify.com/track/" + SpotifyId)]
    [InlineData("daft punk")]
    public void NotSpotify(string link) => Assert.Null(SpotifyLinks.ParseUrl(link));

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", false, "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=10", false, "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", false, "dQw4w9WgXcQ")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ&list=RDAMVM", false, "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/playlist?list=PL123", true, "PL123")]
    public void OnYouTube(string link, bool playlist, string id) =>
        Assert.Equal((playlist ? YouTube.Kind.Playlist : YouTube.Kind.Video, id), YouTube.ParseUrl(link));

    [Theory]
    [InlineData("https://www.youtube.com/@someone")]
    [InlineData("https://youtube.com.example.org/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    public void NotOnYouTube(string link) => Assert.Null(YouTube.ParseUrl(link));

    [Theory]
    [InlineData("https://soundcloud.com/artist/song", true)]
    [InlineData("on.soundcloud.com/abc", true)]
    [InlineData("https://notsoundcloud.com/artist/song", false)]
    [InlineData("two words", false)]
    public void OnSoundCloud(string link, bool yes) => Assert.Equal(yes, SoundCloud.IsUrl(link));
}
