namespace MyPrivateWatchlist.Desktop;

/// <summary>Where the app keeps its files. MOVIELOG_HOME overrides the location (used for testing).</summary>
public static class AppPaths
{
    public static string Home { get; } =
        Environment.GetEnvironmentVariable("MOVIELOG_HOME") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MovieLog");

    public static string Data => Path.Combine(Home, "data");
    public static string WebView => Path.Combine(Home, "webview");
    public static string ErrorLog => Path.Combine(Home, "error.log");
}
