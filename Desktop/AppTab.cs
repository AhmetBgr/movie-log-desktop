using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.WindowsForms;
using Microsoft.Web.WebView2.Core;
using WebView2 = Microsoft.Web.WebView2.WinForms.WebView2;

namespace MyPrivateWatchlist.Desktop;

/// <summary>A tab of an <see cref="AppWindow"/>: a page of the app (<see cref="AppPageTab"/>) or another site (<see cref="WebPageTab"/>).</summary>
public abstract class AppTab : IDisposable
{
    protected AppTab(AppWindow window) => Window = window;

    protected AppWindow Window { get; }
    /// <summary>What the window shows while this tab is selected.</summary>
    public abstract FrameworkElement Content { get; }
    protected abstract WindowsFormsHost Host { get; }
    public WebView2? View { get; protected set; }
    public string Title { get; private set; } = "Movie Log";
    public ImageSource? Icon { get; protected set; }
    public bool IsFullScreen => View?.CoreWebView2?.ContainsFullScreenElement == true;
    protected bool IsClosed { get; private set; }

    /// <summary>The title or icon changed.</summary>
    public event Action? Changed;

    protected void SetTitle(string title)
    {
        Title = title;
        Changed?.Invoke();
    }

    protected void RaiseChanged() => Changed?.Invoke();

    /// <summary>Also tells the page, so one in the background can rest.</summary>
    public void Show(bool visible)
    {
        // The browser view isn't told when what it is in gets hidden, so it goes first
        if (!visible && View != null) View.Visible = false;
        Content.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Host.Child.Visible = visible;
        if (visible && View != null) View.Visible = true;
    }

    /// <summary>What both kinds of tabs need from their browser view.</summary>
    protected void Connect(WebView2 view)
    {
        View = view;
        // Later, because a shortcut may close the view that is raising this event
        view.KeyDown += (_, e) =>
        {
            if (!Window.IsShortcut(e.KeyCode, e.Control, e.Alt)) return;
            e.Handled = true;
            Window.Dispatcher.InvokeAsync(() => Window.RunShortcut(e.KeyCode, e.Shift));
        };
        view.CoreWebView2.ContainsFullScreenElementChanged += (_, _) => Window.UpdateFullScreen();
        Window.FocusPage(this);
    }

    public void Dispose()
    {
        IsClosed = true;
        Host.Dispose(); // also disposes the view
        GC.SuppressFinalize(this);
    }
}

/// <summary>A page of the app itself.</summary>
public sealed class AppPageTab : AppTab
{
    private const string OpenPrefix = "movielog:open:", WindowPrefix = "movielog:window:", ThemePrefix = "movielog:theme:";

    // Embedded players (YouTube) open links from inside their frame, which index.html can't see. Its listener gets them from here.
    private const string FrameLinksScript = """
        if (window.top !== window) {
            const send = href => {
                let url;
                try { url = new URL(href, document.baseURI); } catch { return false; }
                if (!/^https?:$/.test(url.protocol)) return false;
                window.top.postMessage({ movielogOpen: url.href }, "https://0.0.0.1");
                return true;
            };
            const nativeOpen = window.open;
            window.open = function (href) { return href && send(href) ? null : nativeOpen.apply(window, arguments); };
            document.addEventListener("click", e => {
                const link = e.target.closest?.("a[href]");
                if (link && link.target === "_blank" && !e.defaultPrevented && send(link.href)) e.preventDefault();
            });
        }
        """;

    private readonly WindowsFormsHost _host;

    public AppPageTab(AppWindow window, IServiceProvider services, string startPath, bool rememberPage) : base(window)
    {
        Icon = window.Icon;
        var memory = WindowMemory.Current;
        var view = new BlazorWebView { HostPage = "wwwroot/index.html", StartPath = startPath, Services = services, Dock = System.Windows.Forms.DockStyle.Fill };
        view.RootComponents.Add(new RootComponent("#app", typeof(App), null));
        view.RootComponents.Add(new RootComponent("head::after", typeof(HeadOutlet), null));
        view.BlazorWebViewInitializing += (_, e) => e.UserDataFolder = AppPaths.WebView;
        // Links to other sites that would replace the app's page
        view.UrlLoading += (_, e) =>
        {
            if (e.UrlLoadingStrategy != UrlLoadingStrategy.OpenExternally || !WebPageTab.CanOpen(e.Url)) return;
            e.UrlLoadingStrategy = UrlLoadingStrategy.CancelLoad;
            OpenSite(e.Url);
        };
        view.BlazorWebViewInitialized += (_, e) =>
        {
            AppWindow.AnyStarted = true;
            BrowserWarmup.Finish();
            Connect(e.WebView);
            var core = e.WebView.CoreWebView2;
            e.WebView.DefaultBackgroundColor = System.Drawing.ColorTranslator.FromHtml(memory.Background);
            e.WebView.ZoomFactor = memory.Zoom;
            e.WebView.ZoomFactorChanged += (_, _) => { memory.Zoom = e.WebView.ZoomFactor; memory.Save(); };
            if (rememberPage) core.SourceChanged += (_, _) => memory.Visited(core.Source);
            core.DocumentTitleChanged += (_, _) => SetTitle(core.DocumentTitle.Replace(" - Movie Log", ""));
            _ = core.AddScriptToExecuteOnDocumentCreatedAsync(FrameLinksScript);
            core.WebMessageReceived += (_, message) => OnMessage(services, message);
        };
        _host = new WindowsFormsHost { Child = view };
    }

    public override FrameworkElement Content => _host;
    protected override WindowsFormsHost Host => _host;

    /// <summary>Sent by index.html: the theme, and links that a browser would open in a new tab or window.</summary>
    private void OnMessage(IServiceProvider services, CoreWebView2WebMessageReceivedEventArgs message)
    {
        string text;
        try { text = message.TryGetWebMessageAsString(); }
        catch (ArgumentException) { return; }
        if (text == null) return;

        if (text.StartsWith(ThemePrefix, StringComparison.Ordinal))
        {
            if (text[ThemePrefix.Length..].Split(':') is not [var mode, var color]
                || !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9a-fA-F]{6}$")) return;
            var memory = WindowMemory.Current;
            (memory.Dark, memory.Background) = (mode == "dark", color);
            Window.ApplyTheme();
        }
        else if (text.StartsWith(WindowPrefix + "/", StringComparison.Ordinal))
        {
            var path = text[WindowPrefix.Length..];
            Window.Dispatcher.InvokeAsync(() => new AppWindow(services, path).Show());
        }
        else if (text.StartsWith(OpenPrefix + "/", StringComparison.Ordinal))
        {
            var path = text[OpenPrefix.Length..];
            Window.Dispatcher.InvokeAsync(() => Window.AddTab(new AppPageTab(Window, services, path, rememberPage: false), this));
        }
        else if (text.StartsWith(OpenPrefix, StringComparison.Ordinal)
                 && Uri.TryCreate(text[OpenPrefix.Length..], UriKind.Absolute, out var url) && WebPageTab.CanOpen(url))
        {
            OpenSite(url);
        }
    }

    private void OpenSite(Uri url) => Window.Dispatcher.InvokeAsync(() =>
    {
        if (View?.CoreWebView2 is { } core) Window.AddTab(new WebPageTab(Window, core.Environment, url.AbsoluteUri), this);
    });
}

/// <summary>Another site, with a small toolbar. Sign-ins are kept with the app's own browser data.</summary>
public sealed class WebPageTab : AppTab
{
    private readonly DockPanel _content = new();
    private readonly WindowsFormsHost _host;
    private readonly TextBox _address;
    private readonly Button _back, _forward;
    private string _url;

    /// <param name="popup">Set when a site opened this tab; the site then keeps its connection to it, which sign-in windows need.</param>
    public WebPageTab(AppWindow window, CoreWebView2Environment environment, string address,
        CoreWebView2NewWindowRequestedEventArgs? popup = null, CoreWebView2Deferral? deferral = null) : base(window)
    {
        _url = address;
        SetTitle(Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "New tab");

        var view = new WebView2 { Dock = System.Windows.Forms.DockStyle.Fill };
        _host = new WindowsFormsHost { Child = view };
        _back = TabStyle.IconButton("\uE72B", "Back", () => view.CoreWebView2?.GoBack());
        _forward = TabStyle.IconButton("\uE72A", "Forward", () => view.CoreWebView2?.GoForward());
        _back.IsEnabled = _forward.IsEnabled = false;
        var reload = TabStyle.IconButton("\uE72C", "Reload", () => view.CoreWebView2?.Reload());
        var external = TabStyle.IconButton("\uE8A7", "Open in your browser", OpenInBrowser);
        _address = new TextBox
        {
            Text = address, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0), FontSize = 12.5
        };
        _address.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, TabStyle.Text);
        _address.SetResourceReference(System.Windows.Controls.Primitives.TextBoxBase.CaretBrushProperty, TabStyle.Text);
        System.Windows.Automation.AutomationProperties.SetName(_address, "Address");
        _address.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_address.IsKeyboardFocused) return;
            e.Handled = true; // the click would undo the selection
            _address.Focus();
            _address.SelectAll();
        };
        _address.LostKeyboardFocus += (_, _) => _address.Text = _url;
        _address.KeyDown += (_, e) =>
        {
            if (e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Escape)) return;
            e.Handled = true;
            if (e.Key == System.Windows.Input.Key.Enter && ParseAddress(_address.Text) is { } target) view.CoreWebView2?.Navigate(target);
            view.Focus();
        };

        var bar = new DockPanel { Height = 36 };
        bar.SetResourceReference(Panel.BackgroundProperty, TabStyle.Active);
        foreach (var button in new[] { _back, _forward, reload }) bar.Children.Add(button);
        DockPanel.SetDock(external, Dock.Right);
        bar.Children.Add(external);
        bar.Children.Add(_address);
        DockPanel.SetDock(bar, Dock.Top);
        Toolbar = bar;
        _content.Children.Add(bar);
        _content.Children.Add(_host);

        _ = StartAsync(view, environment, address, popup, deferral);
    }

    public override FrameworkElement Content => _content;
    protected override WindowsFormsHost Host => _host;
    public FrameworkElement Toolbar { get; }

    public static bool CanOpen(Uri url) => url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps;

    /// <summary>"reddit.com" or a full address; anything else is searched for.</summary>
    private static string? ParseAddress(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        if (Uri.TryCreate(text, UriKind.Absolute, out var full) && CanOpen(full)) return full.AbsoluteUri;
        if (!text.Contains(' ') && text.Contains('.') && Uri.TryCreate("https://" + text, UriKind.Absolute, out var site)) return site.AbsoluteUri;
        return "https://www.google.com/search?q=" + Uri.EscapeDataString(text);
    }

    private async Task StartAsync(WebView2 view, CoreWebView2Environment environment, string address,
        CoreWebView2NewWindowRequestedEventArgs? popup, CoreWebView2Deferral? deferral)
    {
        // The window has to hold the view first
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        try
        {
            if (IsClosed) return;
            await view.EnsureCoreWebView2Async(environment);
            if (IsClosed) return;

            Connect(view);
            var core = view.CoreWebView2;
            core.DocumentTitleChanged += (_, _) => { if (core.DocumentTitle.Length > 0) SetTitle(core.DocumentTitle); };
            core.SourceChanged += (_, _) =>
            {
                _url = core.Source;
                if (!_address.IsKeyboardFocused) _address.Text = _url; // not while typing
            };
            core.HistoryChanged += (_, _) => (_back.IsEnabled, _forward.IsEnabled) = (core.CanGoBack, core.CanGoForward);
            core.FaviconChanged += async (_, _) => await LoadIconAsync(core);
            core.WindowCloseRequested += (_, _) => Window.Dispatcher.InvokeAsync(() => Window.CloseTab(this));
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (!e.IsUserInitiated) return; // pop-up ads
                var wait = e.GetDeferral();
                Window.Dispatcher.InvokeAsync(() => Window.AddTab(new WebPageTab(Window, environment, e.Uri, e, wait), this));
            };

            if (popup != null) popup.NewWindow = core;
            else core.Navigate(address);
        }
        catch (Exception) when (IsClosed) { } // closed while it was starting
        catch (Exception ex)
        {
            Program.LogError(ex);
            SetTitle("Couldn't open the page");
        }
        finally { deferral?.Complete(); }
    }

    private async Task LoadIconAsync(CoreWebView2 core)
    {
        try
        {
            using var png = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (IsClosed) return;
            using var copy = new MemoryStream(); // the image reader can't use the browser's own stream
            await png.CopyToAsync(copy);
            copy.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = copy;
            image.EndInit();
            Icon = image;
        }
        catch (Exception) { Icon = null; } // no icon, or not a readable one
        if (!IsClosed) RaiseChanged();
    }

    private void OpenInBrowser()
    {
        if (!Uri.TryCreate(_url, UriKind.Absolute, out var url) || !CanOpen(url)) return;
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }
}
