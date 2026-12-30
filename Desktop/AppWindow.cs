using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView.Wpf;

namespace MyPrivateWatchlist.Desktop;

/// <summary>A window showing the app. "Open in new tab" links inside the app open another one of these.</summary>
public class AppWindow : Window
{
    private const string OpenWindowPrefix = "movielog:open:";
    private readonly BlazorWebView _view;

    public static bool AnyStarted { get; private set; }

    public AppWindow(IServiceProvider services, string startPath, bool isMain = false)
    {
        Title = "Movie Log";
        Width = Math.Min(1400, SystemParameters.WorkArea.Width);
        Height = Math.Min(900, SystemParameters.WorkArea.Height);
        MinWidth = 420;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var memory = WindowMemory.Current;
        memory.ApplySize(this, position: isMain);
        if (Environment.ProcessPath is { } exe && System.Drawing.Icon.ExtractAssociatedIcon(exe) is { } icon)
        {
            using (icon)
                Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }

        _view = new BlazorWebView { HostPage = "wwwroot/index.html", StartPath = startPath, Services = services };
        _view.RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = typeof(App) });
        _view.RootComponents.Add(new RootComponent { Selector = "head::after", ComponentType = typeof(HeadOutlet) });
        _view.BlazorWebViewInitializing += (_, e) => e.UserDataFolder = AppPaths.WebView;
        _view.BlazorWebViewInitialized += (_, e) =>
        {
            AnyStarted = true;
            e.WebView.ZoomFactor = memory.Zoom;
            e.WebView.ZoomFactorChanged += (_, _) => { memory.Zoom = e.WebView.ZoomFactor; memory.Save(); };
            if (isMain) e.WebView.CoreWebView2.SourceChanged += (_, _) => memory.Visited(e.WebView.CoreWebView2.Source);
            // Sent by index.html for links that a browser would open in a new tab
            e.WebView.CoreWebView2.WebMessageReceived += (_, message) =>
            {
                string text;
                try { text = message.TryGetWebMessageAsString(); }
                catch (ArgumentException) { return; }
                if (text?.StartsWith(OpenWindowPrefix + "/", StringComparison.Ordinal) != true) return;
                var path = text[OpenWindowPrefix.Length..];
                Dispatcher.InvokeAsync(() => new AppWindow(services, path).Show());
            };
        };
        Content = _view;

        if (isMain) Closing += (_, _) => { memory.ReadSize(this); memory.Save(); };
        Closed += async (_, _) => await _view.DisposeAsync();
    }
}
