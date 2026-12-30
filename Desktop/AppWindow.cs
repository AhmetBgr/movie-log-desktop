using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView.Wpf;

namespace MyPrivateWatchlist.Desktop;

/// <summary>A window showing the app. "Open in new tab" links inside the app open another one of these.</summary>
public class AppWindow : Window
{
    private const string OpenWindowPrefix = "movielog:open:", ThemePrefix = "movielog:theme:";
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
        SourceInitialized += (_, _) => ApplyTheme();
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
            BrowserWarmup.Finish();
            e.WebView.DefaultBackgroundColor = System.Drawing.ColorTranslator.FromHtml(memory.Background);
            e.WebView.ZoomFactor = memory.Zoom;
            e.WebView.ZoomFactorChanged += (_, _) => { memory.Zoom = e.WebView.ZoomFactor; memory.Save(); };
            if (isMain) e.WebView.CoreWebView2.SourceChanged += (_, _) => memory.Visited(e.WebView.CoreWebView2.Source);
            // Sent by index.html: the theme, and links that a browser would open in a new tab
            e.WebView.CoreWebView2.WebMessageReceived += (_, message) =>
            {
                string text;
                try { text = message.TryGetWebMessageAsString(); }
                catch (ArgumentException) { return; }
                if (text?.StartsWith(ThemePrefix, StringComparison.Ordinal) == true && text[ThemePrefix.Length..].Split(':') is [var mode, var color]
                    && System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$"))
                {
                    (memory.Dark, memory.Background) = (mode == "dark", color);
                    ApplyTheme();
                }
                if (text?.StartsWith(OpenWindowPrefix + "/", StringComparison.Ordinal) != true) return;
                var path = text[OpenWindowPrefix.Length..];
                Dispatcher.InvokeAsync(() => new AppWindow(services, path).Show());
            };
        };
        Content = _view;

        if (isMain) Closing += (_, _) => { memory.ReadSize(this); memory.Save(); };
        Closed += async (_, _) => await _view.DisposeAsync();
    }

    private void ApplyTheme()
    {
        var memory = WindowMemory.Current;
        Background = (Brush)new BrushConverter().ConvertFromInvariantString(memory.Background)!;
        var dark = memory.Dark ? 1 : 0;
        // Does nothing on Windows versions that can't
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, UseImmersiveDarkMode, ref dark, sizeof(int));
    }

    private const int UseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
