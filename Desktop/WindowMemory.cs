using System.Text.Json;
using System.Windows;

namespace MyPrivateWatchlist.Desktop;

/// <summary>Window size, position, zoom and page, kept between runs. Belongs to this PC, so backups don't include it.</summary>
public class WindowMemory
{
    private static readonly string FilePath = Path.Combine(AppPaths.Home, "window.json");
    private static readonly string[] Pages = ["/library", "/discovery"];

    public static WindowMemory Current { get; } = Load();

    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    public double Zoom { get; set; } = 1;
    public string Page { get; set; } = "/";
    /// <summary>From the color theme, so the window has the right colors before the page is up.</summary>
    public bool Dark { get; set; }
    public string Background { get; set; } = "#f8fafc";

    private static WindowMemory Load()
    {
        try { return JsonSerializer.Deserialize<WindowMemory>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // not worth an error message
    }

    /// <summary>Main pages are remembered; a search or a single film is not a place to start.</summary>
    public void Visited(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) return;
        if (uri.AbsolutePath == "/" || Pages.Any(p => uri.AbsolutePath == p || uri.AbsolutePath.StartsWith(p + "/", StringComparison.Ordinal)))
            Page = uri.AbsolutePath;
    }

    public void ApplySize(Window window, bool position)
    {
        if (Width < window.MinWidth || Height < window.MinHeight) return; // nothing saved yet
        window.Width = Math.Min(Width, SystemParameters.VirtualScreenWidth);
        window.Height = Math.Min(Height, SystemParameters.VirtualScreenHeight);
        if (!position) return;

        // The monitor it was on may be gone, so enough of the title bar has to be reachable
        var screens = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var visible = Rect.Intersect(screens, new Rect(Left, Top, window.Width, 30));
        if (!visible.IsEmpty && visible.Width >= 120 && visible.Height >= 20)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = Left;
            window.Top = Top;
        }
        if (Maximized) window.WindowState = WindowState.Maximized;
    }

    public void ReadSize(Window window)
    {
        var bounds = window.RestoreBounds; // the normal size, also while maximized or minimized
        if (bounds.IsEmpty) return;
        (Left, Top, Width, Height) = (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        if (window.WindowState != WindowState.Minimized) Maximized = window.WindowState == WindowState.Maximized;
    }
}
