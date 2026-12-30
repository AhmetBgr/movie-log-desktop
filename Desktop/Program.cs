using System.Globalization;
using System.Windows;
using ApexCharts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyPrivateWatchlist.Models;
using MyPrivateWatchlist.Services;

namespace MyPrivateWatchlist.Desktop;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // One process at a time: two would overwrite each other's data. A second launch just shows the first.
        var id = "MovieLog-" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(AppPaths.Home.ToLowerInvariant()).Take(80).ToArray());
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, id, out var isFirst);
        if (!isFirst)
        {
            showSignal.Set();
            return;
        }

        // The app formats numbers into CSS and parses CSV headers, so keep it independent of the Windows region.
        var culture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = culture;

        Directory.CreateDirectory(AppPaths.Data);

        BrowserWarmup.Start();
        // The library is read while the window and the page are still starting. WatchlistService picks it up.
        LocalStorageService.PreloadCompressed<List<WatchlistItemSlim>>("my_movie_list_slim");
        LocalStorageService.PreloadCompressed<Dictionary<string, WatchlistItemDetails>>("my_movie_details");

        var app = new Application { ShutdownMode = ShutdownMode.OnLastWindowClose };
        app.DispatcherUnhandledException += (_, e) =>
        {
            LogError(e.Exception);
            e.Handled = true;
            // Once the page is up, errors show in its own error bar. Before that there would only be a blank window.
            if (AppWindow.AnyStarted) return;
            MessageBox.Show($"Movie Log could not start.\n\n{e.Exception.Message}\n\nDetails: {AppPaths.ErrorLog}",
                "Movie Log", MessageBoxButton.OK, MessageBoxImage.Error);
            app.Shutdown(1);
        };

        using var services = BuildServices();
        ThreadPool.RegisterWaitForSingleObject(showSignal,
            (_, _) => app.Dispatcher.InvokeAsync(() =>
            {
                if (app.Windows.OfType<AppWindow>().FirstOrDefault() is not { } window) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            }), null, Timeout.Infinite, executeOnlyOnce: false);

        app.Run(new AppWindow(services, WindowMemory.Current.Page, isMain: true));
    }

    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddWindowsFormsBlazorWebView();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .Build());

        services.AddSingleton(_ =>
        {
            var http = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            });
            // Browsers add this by themselves; GitHub and Wikipedia refuse requests without it.
            http.DefaultRequestHeaders.UserAgent.ParseAdd("MovieLog/1.0");
            return http;
        });

        services.AddScoped<LocalStorageService>();
        services.AddScoped<WatchlistService>();
        services.AddScoped<GistSyncService>();
        services.AddScoped<AutoSyncService>();
        services.AddScoped<SupabaseApi>();
        services.AddScoped<SupabaseSyncService>();
        services.AddScoped<SupabaseAutoSyncService>();
        services.AddScoped<OpenOnLinkService>();
        services.AddSingleton<PlaybackTracker>();
        services.AddScoped<ReadyService>();
        services.AddApexCharts();
        return services.BuildServiceProvider();
    }

    private static void LogError(Exception ex)
    {
        try { File.AppendAllText(AppPaths.ErrorLog, $"{DateTime.Now:u} {ex}{Environment.NewLine}{Environment.NewLine}"); }
        catch (IOException) { }
    }
}
