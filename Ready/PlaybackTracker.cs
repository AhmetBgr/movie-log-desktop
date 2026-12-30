using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MyPrivateWatchlist.Services;

public class WatchProgress
{
    public long PositionMs { get; set; }
    public long DurationMs { get; set; }
    public DateTime Updated { get; set; }
    /// <summary>The "mark as watched?" question was answered.</summary>
    public bool Asked { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public double Fraction => DurationMs > 0 ? Math.Clamp((double)PositionMs / DurationMs, 0, 1) : 0;
    /// <summary>Close enough to the end that only credits are left.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Finished => Fraction >= 0.9;
}

/// <summary>
/// Follows what PotPlayer is playing and remembers how far each file was watched. Asks every PotPlayer window through
/// its message API, so it also notices files opened from Explorer and the player moving on to the next episode.
/// One instance for the whole app; used on the UI thread only.
/// </summary>
public sealed class PlaybackTracker : IDisposable
{
    private const string StorageKey = "ready_progress";
    private const int WmUser = 0x0400, WmCopyData = 0x004A;
    private const int GetTotalTime = 0x5002, GetCurrentTime = 0x5004, GetPlayStatus = 0x5006, GetFileName = 0x6020;

    private readonly LocalStorageService _storage = new();
    private readonly DispatcherTimer _timer;
    private readonly HwndSource _receiver;
    private readonly Dictionary<string, WatchProgress> _progress;
    /// <summary>Per player window: what it plays and since when.</summary>
    private readonly Dictionary<nint, (string Path, DateTime Since)> _sessions = new();
    private HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastSave = DateTime.MinValue;
    private bool _dirty;

    public event Action? OnChanged;

    public PlaybackTracker()
    {
        _progress = new(_storage.GetAsync<Dictionary<string, WatchProgress>>(StorageKey).Result ?? new(), StringComparer.OrdinalIgnoreCase);
        // Invisible window that PotPlayer sends the file name to
        _receiver = new HwndSource(new HwndSourceParameters("MovieLogPlayback") { ParentWindow = -3, WindowStyle = 0 });
        _receiver.AddHook(OnMessage);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    /// <summary>Only files in the Ready folders are followed, nothing else the player opens.</summary>
    public void SetKnownFiles(IEnumerable<string> paths) => _known = new(paths, StringComparer.OrdinalIgnoreCase);

    public WatchProgress? Get(string path) => _progress.GetValueOrDefault(path);

    public void Clear(string path)
    {
        if (!_progress.Remove(path)) return;
        Save();
        OnChanged?.Invoke();
    }

    public void MarkAsked(string path)
    {
        if (Get(path) is not { } progress) return;
        progress.Asked = true;
        Save();
        OnChanged?.Invoke();
    }

    private void Poll()
    {
        var players = PlayerWindows();
        var closed = _sessions.Keys.Except(players).ToList();
        foreach (var window in closed) _sessions.Remove(window);
        // The answer comes back as WM_COPYDATA, handled in OnMessage
        foreach (var window in players) Send(window, GetFileName, _receiver.Handle);
        if (_dirty && (closed.Count > 0 || DateTime.UtcNow - _lastSave > TimeSpan.FromSeconds(10))) Save();
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WmCopyData) return 0;
        var data = Marshal.PtrToStructure<CopyData>(lParam);
        if (data.Id != GetFileName || data.Size <= 0 || data.Size > 65536) return 0;
        handled = true;
        var path = Marshal.PtrToStringUTF8(data.Data, data.Size).TrimEnd('\0');
        // PotPlayer waits for us right now, so ask for the position once this returns
        _receiver.Dispatcher.InvokeAsync(() =>
        {
            foreach (var window in PlayerWindows().Where(w => wParam == 0 || w == wParam)) Record(window, path);
        });
        return 1;
    }

    private void Record(nint window, string path)
    {
        if (!_known.Contains(path)) { _sessions.Remove(window); return; }
        var duration = Send(window, GetTotalTime, 0);
        var position = Send(window, GetCurrentTime, 0);
        var status = Send(window, GetPlayStatus, 0);
        if (duration <= 0 || position < 0 || position > duration || status is not (1 or 2)) return; // 1 paused, 2 playing

        var now = DateTime.UtcNow;
        if (!_sessions.TryGetValue(window, out var session) || !session.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
            _sessions[window] = session = (path, now);

        var known = Get(path);
        if (known?.PositionMs == position) return;
        // A quick peek is not watching, and must not throw away an earlier position
        if (known == null && position < Math.Min(30_000, duration / 20)) return;
        if (known != null && position < known.PositionMs && now - session.Since < TimeSpan.FromMilliseconds(Math.Min(60_000, duration / 10))) return;

        var progress = known ?? (_progress[path] = new WatchProgress());
        progress.PositionMs = position;
        progress.DurationMs = duration;
        progress.Updated = now;
        if (!progress.Finished) progress.Asked = false;
        _dirty = true;
        OnChanged?.Invoke();
    }

    private void Save()
    {
        _dirty = false;
        _lastSave = DateTime.UtcNow;
        _ = _storage.SaveAsync(StorageKey, _progress);
    }

    // ── Starting files ───────────────────────────────────────────────────

    /// <summary>Opens a file in the default player, at the given position if that player is PotPlayer.</summary>
    public static void Open(string path, long startMs)
    {
        var player = DefaultPlayer(Path.GetExtension(path));
        if (startMs > 0 && player != null && Path.GetFileName(player).StartsWith("PotPlayer", StringComparison.OrdinalIgnoreCase))
        {
            var start = new ProcessStartInfo(player);
            start.ArgumentList.Add(path);
            start.ArgumentList.Add($"/seek={TimeSpan.FromMilliseconds(startMs):hh\\:mm\\:ss}");
            Process.Start(start)?.Dispose();
        }
        else Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    public static bool CanTrack(string path) =>
        Path.GetFileName(DefaultPlayer(Path.GetExtension(path)))?.StartsWith("PotPlayer", StringComparison.OrdinalIgnoreCase) == true;

    private static string? DefaultPlayer(string extension)
    {
        const int executable = 2;
        var length = 1024;
        var buffer = new StringBuilder(length);
        return AssocQueryString(0, executable, extension, "open", buffer, ref length) == 0 ? buffer.ToString() : null;
    }

    // ── Win32 ────────────────────────────────────────────────────────────

    private static List<nint> PlayerWindows()
    {
        var found = new List<nint>();
        foreach (var name in new[] { "PotPlayer64", "PotPlayer" })
            for (var w = FindWindowEx(0, 0, name, null); w != 0; w = FindWindowEx(0, w, name, null)) found.Add(w);
        return found;
    }

    private static long Send(nint window, nint command, nint argument)
    {
        const uint abortIfHung = 2;
        return SendMessageTimeout(window, WmUser, command, argument, abortIfHung, 200, out var result) == 0 ? -1 : result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyData { public nint Id; public int Size; public nint Data; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, int what, string association, string? verb, StringBuilder output, ref int length);

    public void Dispose()
    {
        _timer.Stop();
        if (_dirty) Save();
        _receiver.Dispose();
    }
}
