using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Keys = System.Windows.Forms.Keys;

namespace MyPrivateWatchlist.Desktop;

/// <summary>
/// A window showing the app. "Open in new tab" links inside the app, and links to other sites, open as tabs in it.
/// The tab bar is only there while there is more than one tab. The first tab is the app and stays open.
/// </summary>
public class AppWindow : Window
{
    private const double MaxTabWidth = 220;
    private readonly List<(AppTab Tab, Border Header)> _tabs = [];
    private readonly Grid _pages = new() { Focusable = true, FocusVisualStyle = null };
    private readonly UniformGrid _headers = new() { Rows = 1, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _strip;
    private AppTab _selected;
    private (WindowState State, WindowStyle Style, ResizeMode Resize)? _beforeFullScreen;

    public static bool AnyStarted { get; set; }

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

        // The Windows Forms view, because it draws straight to the window. The WPF one copies the page into the
        // window as an image, over and over, which keeps the CPU busy even when nothing changes.
        System.Windows.Forms.WindowsFormsSynchronizationContext.AutoInstall = false;

        _strip = new Border { Child = _headers, Height = 36, Padding = new Thickness(6, 4, 6, 0), Visibility = Visibility.Collapsed };
        _strip.SetResourceReference(Border.BackgroundProperty, TabStyle.Strip);
        DockPanel.SetDock(_strip, Dock.Top);
        Content = new DockPanel { Children = { _strip, _pages } };

        _selected = new AppPageTab(this, services, startPath, rememberPage: isMain);
        AddTab(_selected, null);

        PreviewKeyDown += (_, e) =>
        {
            var key = (Keys)KeyInterop.VirtualKeyFromKey(e.Key);
            if (!IsShortcut(key, Keyboard.Modifiers.HasFlag(ModifierKeys.Control), Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))) return;
            e.Handled = true;
            RunShortcut(key, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        };
        Closing += (_, _) =>
        {
            SetFullScreen(false);
            if (!isMain) return;
            memory.ReadSize(this);
            memory.Save();
        };
        Closed += (_, _) => { foreach (var (tab, _) in _tabs) tab.Dispose(); };
    }

    /// <summary>Adds a tab next to the one it was opened from, and shows it.</summary>
    public void AddTab(AppTab tab, AppTab? opener)
    {
        var header = CreateHeader(tab, canClose: _tabs.Count > 0);
        var index = IndexOf(opener) + 1;
        _tabs.Insert(index, (tab, header));
        _headers.Children.Insert(index, header);
        _pages.Children.Add(tab.Content);
        Select(tab);
    }

    public void CloseTab(AppTab tab)
    {
        var index = IndexOf(tab);
        if (index <= 0) return; // the first one stays
        var header = _tabs[index].Header;
        // The one before it is usually where it was opened
        if (tab == _selected) Select(_tabs[index - 1].Tab);
        _tabs.RemoveAt(index);
        _headers.Children.Remove(header);
        _pages.Children.Remove(tab.Content);
        tab.Dispose();
        UpdateStrip();
    }

    private int IndexOf(AppTab? tab) => _tabs.FindIndex(t => t.Tab == tab);

    private void Select(AppTab tab)
    {
        // Hiding the page that has the keyboard would pass it on like the Tab key does, which selects the first link
        // (the logo) of the next page
        if (_selected != tab) Keyboard.Focus(_pages);
        _selected = tab;
        foreach (var (other, header) in _tabs)
        {
            other.Show(other == tab);
            header.SetResourceReference(Border.BackgroundProperty, other == tab ? TabStyle.Active : TabStyle.Strip);
        }
        UpdateFullScreen();
        UpdateStrip();
        FocusPage(tab);
    }

    /// <summary>Gives the page the keyboard if its tab is selected. Also called when the page is ready.</summary>
    public void FocusPage(AppTab tab) => Dispatcher.InvokeAsync(() =>
    {
        if (_selected == tab && IsActive) tab.View?.Focus();
    }, System.Windows.Threading.DispatcherPriority.Input);

    private void UpdateStrip()
    {
        _strip.Visibility = _tabs.Count > 1 && _beforeFullScreen == null ? Visibility.Visible : Visibility.Collapsed;
        _headers.MaxWidth = _tabs.Count * MaxTabWidth;
    }

    private Border CreateHeader(AppTab tab, bool canClose)
    {
        var image = new Image { Width = 16, Height = 16, Margin = new Thickness(0, 0, 7, 0) };
        var title = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        title.SetResourceReference(TextBlock.ForegroundProperty, TabStyle.Text);
        var row = new DockPanel();
        if (canClose)
        {
            var close = TabStyle.IconButton("\uE8BB", "Close tab (Ctrl+W)", () => CloseTab(tab), size: 20, glyphSize: 9);
            DockPanel.SetDock(close, Dock.Right);
            row.Children.Add(close);
        }
        row.Children.Add(image);
        row.Children.Add(title);
        var header = new Border { Child = row, MaxWidth = MaxTabWidth, CornerRadius = new CornerRadius(7, 7, 0, 0), Padding = new Thickness(10, 0, 6, 0) };

        void Update()
        {
            title.Text = tab.Title;
            header.ToolTip = tab.Title;
            image.Source = tab.Icon;
            image.Visibility = tab.Icon == null ? Visibility.Collapsed : Visibility.Visible;
        }
        Update();
        tab.Changed += Update;
        header.MouseLeftButtonDown += (_, _) => Select(tab);
        header.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) CloseTab(tab); };
        return header;
    }

    /// <summary>Ctrl+Tab, Ctrl+Shift+Tab and Ctrl+W, while there are tabs.</summary>
    public bool IsShortcut(Keys key, bool control, bool alt) => control && !alt && _tabs.Count > 1 && key is (Keys.Tab or Keys.W);

    public void RunShortcut(Keys key, bool shift)
    {
        if (key == Keys.W) CloseTab(_selected);
        else Select(_tabs[(IndexOf(_selected) + (shift ? _tabs.Count - 1 : 1)) % _tabs.Count].Tab);
    }

    /// <summary>A video in the selected tab went to full screen or came back from it.</summary>
    public void UpdateFullScreen() => SetFullScreen(_selected.IsFullScreen);

    private void SetFullScreen(bool on)
    {
        if (on == (_beforeFullScreen != null)) return;
        if (on)
        {
            _beforeFullScreen = (WindowState, WindowStyle, ResizeMode);
            WindowState = WindowState.Normal; // a maximized window wouldn't grow over the taskbar
            (WindowStyle, ResizeMode) = (WindowStyle.None, ResizeMode.NoResize);
            WindowState = WindowState.Maximized;
        }
        else if (_beforeFullScreen is { } before)
        {
            _beforeFullScreen = null;
            WindowState = WindowState.Normal;
            (WindowStyle, ResizeMode) = (before.Style, before.Resize);
            WindowState = before.State;
        }
        foreach (var (tab, _) in _tabs)
            if (tab is WebPageTab web) web.Toolbar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        UpdateStrip();
    }

    public void ApplyTheme()
    {
        var memory = WindowMemory.Current;
        Background = (Brush)new BrushConverter().ConvertFromInvariantString(memory.Background)!;
        TabStyle.Apply(Resources, memory.Background, memory.Dark);
        var dark = memory.Dark ? 1 : 0;
        // Does nothing on Windows versions that can't
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, UseImmersiveDarkMode, ref dark, sizeof(int));
    }

    private const int UseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
