using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Sidebar;

/// <summary>
/// The side panel: a borderless, always-on-top window that slides in from the right edge of the monitor the game is on.
/// Its content is the web UI in ui/, hosted by WebView2 and talking to the app through JSON messages.
/// </summary>
public sealed class PanelWindow : Window
{
    // The panel is designed at 440 × 1080 and keeps that shape on every screen: its width follows the screen
    // height, and its content grows with it (like the Quick Access Menu on Steam Deck).
    private const double DesignWidth = 440, DesignHeight = 1080;
    private const int PanelWidthDip = 440;
    private const int SlideMs = 140;
    private const string Host = "panel.sidebar";

    private readonly WebView2 _web = new();
    private readonly DispatcherTimer _slide = new() { Interval = TimeSpan.FromMilliseconds(8) };
    private IntPtr _hwnd;
    private bool _uiReady;
    private bool _open;
    private bool _closingForGood;
    private IntPtr _returnFocusTo;

    // Geometry of the current slide, in physical pixels.
    private int _top, _height, _width, _xShown, _xHidden;
    private DateTime _slideStart;
    private bool _slidingIn;

    public event Action<JsonElement>? MessageReceived;
    public event Action<bool>? OpenChanged;
    public bool IsOpen => _open;

    public PanelWindow()
    {
        Title = "Sidebar";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        Background = new SolidColorBrush(Color.FromRgb(0x0e, 0x14, 0x1b));
        Width = PanelWidthDip;
        Height = 800;
        Left = -32000; // created off screen; only ever shown through Open()
        Top = -32000;
        Content = _web;
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x0e, 0x14, 0x1b);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            // Tool window: never in Alt+Tab or the taskbar.
            var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex = (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        };
        Deactivated += (_, _) => { if (_open && !_slidingIn) Close(returnFocus: false); };
        Closing += (_, e) => { if (!_closingForGood) { e.Cancel = true; Close(returnFocus: true); } };
        _slide.Tick += (_, _) => SlideStep();
    }

    /// <summary>Creates the window and the web UI once at startup, so the first open is instant.</summary>
    public async Task InitializeAsync()
    {
        Show();
        Hide();
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, System.IO.Path.Combine(AppPaths.DataDir, "WebView2"));
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
#if !DEBUG
            core.Settings.AreDevToolsEnabled = false;
#endif
            core.SetVirtualHostNameToFolderMapping(Host, AppPaths.UiDir, CoreWebView2HostResourceAccessKind.DenyCors);
            core.WebMessageReceived += OnWebMessage;
            core.NewWindowRequested += (_, e) => e.Handled = true; // the panel never opens pop-ups
            core.Navigate($"https://{Host}/index.html");
        }
        catch (Exception ex)
        {
            Log.Error("WebView2 could not start. Is the WebView2 runtime installed?", ex);
            MessageBox.Show("Sidebar needs the Microsoft Edge WebView2 Runtime.\nIt is part of Windows 11 and can be installed on Windows 10 from Microsoft.",
                "Sidebar", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var msg = doc.RootElement.Clone();
            if (msg.TryGetProperty("type", out var t) && t.GetString() == "ready") _uiReady = true;
            MessageReceived?.Invoke(msg);
        }
        catch (Exception ex)
        {
            Log.Error("Bad message from the panel UI", ex);
        }
    }

    public void Send(object message)
    {
        if (!_uiReady || _web.CoreWebView2 is null) return;
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public void Toggle(IntPtr gameWindow)
    {
        if (_open) Close(returnFocus: true);
        else Open(gameWindow);
    }

    /// <summary>Slides the panel in on the monitor that shows the given window (the game), or the foreground one.</summary>
    public void Open(IntPtr gameWindow)
    {
        if (_open) return;
        _returnFocusTo = Native.GetForegroundWindow();
        var anchor = gameWindow != IntPtr.Zero ? gameWindow : _returnFocusTo;

        var monitor = Native.MonitorFromWindow(anchor, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        Native.GetMonitorInfo(monitor, ref info);
        Native.GetDpiForMonitor(monitor, 0, out var dpi, out _);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;

        // Full monitor height: over a fullscreen game the taskbar is not visible anyway.
        var r = info.rcMonitor;
        _top = r.Top;
        _height = r.Bottom - r.Top;
        _width = (int)Math.Round(_height * DesignWidth / DesignHeight);
        // WebView2 already applies the monitor's DPI scale; the zoom adds the rest so the design fills the panel.
        var zoom = Math.Clamp(_height / DesignHeight / scale, 0.5, 3.0);
        if (Math.Abs(_web.ZoomFactor - zoom) > 0.001) _web.ZoomFactor = zoom;
        _xShown = r.Right - _width;
        _xHidden = r.Right;

        _open = true;
        _slidingIn = true;
        OpenChanged?.Invoke(true);
        Show();
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _xHidden, _top, _width, _height, Native.SWP_SHOWWINDOW);
        TakeFocus();
        _web.Focus();
        Send(new { type = "shown" });
        StartSlide();
    }

    /// <summary>
    /// Brings the panel to the front for the keyboard. Windows only lets the foreground app hand on the focus
    /// (strictly so in Xbox mode), so the panel joins the input of the window in front for a moment.
    /// The controller and the mouse work either way: Sidebar reads the controller itself.
    /// </summary>
    private void TakeFocus()
    {
        Activate();
        if (Native.GetForegroundWindow() == _hwnd) return;
        var front = Native.GetForegroundWindow();
        var frontThread = front == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(front, out _);
        var ownThread = Native.GetCurrentThreadId();
        if (frontThread == 0 || frontThread == ownThread) return;
        if (!Native.AttachThreadInput(ownThread, frontThread, true)) return;
        try
        {
            Native.SetForegroundWindow(_hwnd);
            Native.BringWindowToTop(_hwnd);
        }
        finally { Native.AttachThreadInput(ownThread, frontThread, false); }
        if (Native.GetForegroundWindow() != _hwnd) Log.Info("[panel] Windows kept the focus on the game: keyboard needs a click, controller and mouse work");
    }

    public void Close(bool returnFocus)
    {
        if (!_open) return;
        _open = false;
        _slidingIn = false;
        OpenChanged?.Invoke(false);
        Send(new { type = "hidden" });
        StartSlide();
        if (returnFocus && _returnFocusTo != IntPtr.Zero && Native.IsWindow(_returnFocusTo))
            Native.SetForegroundWindow(_returnFocusTo);
    }

    private void StartSlide()
    {
        _slideStart = DateTime.UtcNow;
        _slide.Start();
    }

    private void SlideStep()
    {
        var t = Math.Clamp((DateTime.UtcNow - _slideStart).TotalMilliseconds / SlideMs, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);
        var from = _open ? _xHidden : _xShown;
        var to = _open ? _xShown : _xHidden;
        var x = (int)Math.Round(from + (to - from) * eased);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, _top, _width, _height, Native.SWP_NOACTIVATE);

        if (t < 1) return;
        _slide.Stop();
        _slidingIn = false;
        if (!_open) Hide();
    }

    public void Shutdown()
    {
        _closingForGood = true;
        base.Close();
    }
}
