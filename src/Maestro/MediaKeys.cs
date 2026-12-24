using System.Runtime.InteropServices;
using Windows.Media.Control;

namespace Maestro;

/// <summary>
/// Hardware media keys (Play/Pause, Next, Previous, Stop), taken as global hotkeys so background Spotify never sees them.
///
/// With its media overlay off (MediaControls/SpotifyApp turn it off so Maestro is the only Windows media session), Spotify
/// listens for media keys through a shell hook instead: every key press that no window handles is broadcast to it, and
/// it plays or pauses no matter which app Windows is controlling. Fn+F5 then started Spotify next to Maestro, and the
/// next press paused Maestro but started Spotify again. A registered hotkey is consumed before that broadcast happens.
///
/// Each key goes where Windows would have sent it: the current media session. That's Maestro (or the Spotify it drives)
/// most of the time; when another app is current (a video in a browser), the key is passed on to that app's session.
/// </summary>
sealed class MediaKeys : IDisposable
{
    public const int WM_HOTKEY = 0x0312;
    const uint MOD_NOREPEAT = 0x4000;
    const int IdBase = 0x4D00; // hotkey ids: IdBase + virtual key

    static readonly Dictionary<int, string> Commands = new() // by virtual key
    {
        [0xB3] = "toggle", // VK_MEDIA_PLAY_PAUSE
        [0xB0] = "next", // VK_MEDIA_NEXT_TRACK
        [0xB1] = "prev", // VK_MEDIA_PREV_TRACK
        [0xB2] = "stop", // VK_MEDIA_STOP
    };

    readonly IntPtr hwnd;
    readonly Action<string> onCommand;
    readonly Func<string, bool> isOurs;
    readonly Task<GlobalSystemMediaTransportControlsSessionManager> sessions = Sessions();

    /// <param name="onCommand">Maestro's handler: "toggle", "next", "prev" or "stop".</param>
    /// <param name="isOurs">Whether a media session (by app id, e.g. "Spotify.exe") counts as Maestro's own.</param>
    public MediaKeys(IntPtr hwnd, Action<string> onCommand, Func<string, bool> isOurs)
    {
        (this.hwnd, this.onCommand, this.isOurs) = (hwnd, onCommand, isOurs);
        // Fails if another app holds the key; Windows then routes it as before (to the current media session).
        foreach (var vk in Commands.Keys) RegisterHotKey(hwnd, IdBase + vk, MOD_NOREPEAT, (uint)vk);
    }

    // Async, so that failing (Windows N has no media features) only means there are no other apps to send keys to.
    static async Task<GlobalSystemMediaTransportControlsSessionManager> Sessions() => await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

    /// <summary>Handle a WM_HOTKEY. Returns false if it isn't one of ours.</summary>
    public bool OnHotKey(int id)
    {
        if (!Commands.TryGetValue(id - IdBase, out var cmd)) return false;
        if (!SendToOtherApp(cmd)) onCommand(cmd);
        return true;
    }

    /// <summary>Send the key to the current media session if it belongs to another app. False if it's Maestro's (or none).</summary>
    bool SendToOtherApp(string cmd)
    {
        try
        {
            var session = sessions.IsCompletedSuccessfully ? sessions.Result.GetCurrentSession() : null;
            if (session == null || isOurs(session.SourceAppUserModelId)) return false;
            _ = cmd switch
            {
                "toggle" => session.TryTogglePlayPauseAsync(),
                "next" => session.TrySkipNextAsync(),
                "prev" => session.TrySkipPreviousAsync(),
                _ => session.TryStopAsync(),
            };
            return true;
        }
        catch (COMException) { return false; } // that app just closed
    }

    public void Dispose()
    {
        foreach (var vk in Commands.Keys) UnregisterHotKey(hwnd, IdBase + vk);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
