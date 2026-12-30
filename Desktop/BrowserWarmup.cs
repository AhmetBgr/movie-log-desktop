using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace MyPrivateWatchlist.Desktop;

/// <summary>
/// Starts the WebView2 browser process while the window is still being made. That takes longer than anything else
/// at startup. The app's own view then joins the running process, because it uses the same data folder and options.
/// </summary>
public static class BrowserWarmup
{
    private static readonly IntPtr MessageOnlyWindow = new(-3);
    private static Dispatcher? _dispatcher;
    private static volatile bool _done;

    public static void Start()
    {
        var thread = new Thread(() =>
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            _dispatcher.InvokeAsync(RunAsync);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Browser warmup" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Call when the real view is up (or failed): the hidden one has done its job.</summary>
    public static void Finish()
    {
        _done = true;
        _dispatcher?.InvokeAsync(CloseIfDone);
    }

    private static CoreWebView2Controller? _controller;

    private static async Task RunAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebView);
            _controller = await environment.CreateCoreWebView2ControllerAsync(MessageOnlyWindow);
        }
        catch (Exception)
        {
            // Only a head start: the real view starts the browser itself and reports any problem
            _done = true;
        }
        CloseIfDone();
    }

    private static void CloseIfDone()
    {
        if (!_done) return;
        _controller?.Close();
        _controller = null;
    }
}
