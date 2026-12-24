using System.Text.Json.Nodes;
using Windows.Media;
using Windows.Storage.Streams;

namespace Maestro;

/// <summary>
/// Maestro's own entry in Windows' media controls: one card and one set of buttons (Play/Pause, Next, Previous, Stop)
/// across Spotify, YouTube, and SoundCloud.
/// </summary>
sealed class MediaControls : IDisposable
{
    readonly SystemMediaTransportControls smtc;
    string? shown; // the song on the card

    public MediaControls(IntPtr hwnd, Action<string> onCommand)
    {
        smtc = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
        smtc.IsEnabled = false;
        smtc.ButtonPressed += (_, e) =>
        {
            var cmd = e.Button switch
            {
                SystemMediaTransportControlsButton.Play => "play",
                SystemMediaTransportControlsButton.Pause => "pause",
                SystemMediaTransportControlsButton.Stop => "stop",
                SystemMediaTransportControlsButton.Next => "next",
                SystemMediaTransportControlsButton.Previous => "prev",
                _ => null,
            };
            if (cmd != null) onCommand(cmd);
        };
    }

    public void Update(JsonObject m)
    {
        var status = m.Str("status");
        smtc.IsEnabled = smtc.IsPlayEnabled = smtc.IsPauseEnabled = smtc.IsStopEnabled = status != "closed";
        smtc.IsNextEnabled = smtc.IsPreviousEnabled = m["hasQueue"]?.GetValue<bool>() == true;
        smtc.PlaybackStatus = status switch
        {
            "playing" => MediaPlaybackStatus.Playing,
            "paused" => MediaPlaybackStatus.Paused,
            _ => MediaPlaybackStatus.Closed,
        };

        var song = $"{m.Str("title")}\n{m.Str("artist")}\n{m.Str("art")}";
        if (song == shown) return;
        shown = song;
        var card = smtc.DisplayUpdater;
        card.ClearAll();
        if (status != "closed")
        {
            card.Type = MediaPlaybackType.Music;
            card.MusicProperties.Title = m.Str("title") ?? "";
            card.MusicProperties.Artist = m.Str("artist") ?? "";
            if (Uri.TryCreate(m.Str("art"), UriKind.Absolute, out var art)) card.Thumbnail = RandomAccessStreamReference.CreateFromUri(art);
        }
        card.Update();
    }

    public void Dispose() => smtc.IsEnabled = false;
}
