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
    // height, and its content grows with it (like the Quick Access Menu in SteamOS).
    private const double DesignWidth = 440, DesignHeight = 1080;
    private const int PanelWidthDip = 440;
    private const int SlideMs = 160;
    private const int Parked = -32000; // where the closed panel waits, ready to draw (off every screen)
    private const string Host = "panel.sidebar";

    private readonly WebView2 _web = new();
    private int _slideGeneration; // a new slide ends the one before
    private IntPtr _hwnd;
    private bool _uiReady;
    private bool _open;
    private bool _closingForGood;
    private IntPtr _returnFocusTo;

    // Geometry of the current slide, in physical pixels.
    private int _top, _height, _width, _xShown, _xHidden;

    private bool _slidingIn;

    public event Action<JsonElement>? MessageReceived;
    /// <summary>The panel has slid fully in (heavier work such as the channel meter starts only then).</summary>
    public event Action? SlideInFinished;

    // The slide in waits until the page has drawn its new content, so the first frames do not compete with it.
    private bool _pendingSlide;
    private System.Windows.Threading.DispatcherTimer? _paintTimeout;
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
            if (_excludedFromCapture) SetCaptureExcluded(true);
        };
        Deactivated += (_, _) =>
        {
            if (!_open || _slidingIn || _dialogOpen || StayOpen) return;
            // Decided a moment later, once Windows has set the new foreground window.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (!_open || IsActive) return;
                var helper = HelperInFront();
                if (helper is not null)
                {
                    // One of Sidebar's own helpers (HWiNFO, RTSS, Lossless Scaling, an engine) starting up took the
                    // focus: that is not the user leaving the panel.
                    Log.Info($"[panel] focus taken by {helper} (Sidebar's own): panel stays");
                    TakeFocus();
                    return;
                }
                Close(returnFocus: false);
            });
        };
        Closing += (_, e) => { if (!_closingForGood) { e.Cancel = true; Close(returnFocus: true); } };
    }

    private bool _excludedFromCapture;
    private bool _dialogOpen;

    /// <summary>Lets the user pick files; the panel stays open while the dialog is shown. Null when cancelled.</summary>
    public string[]? PickFiles(string title, string filter)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, Multiselect = true, CheckFileExists = true };
        _dialogOpen = true;
        try { return dialog.ShowDialog(this) == true ? dialog.FileNames : null; }
        finally
        {
            _dialogOpen = false;
            if (_open) { TakeFocus(); _web.Focus(); }
        }
    }

    /// <summary>
    /// While the shader shades the whole screen, the panel is left out of screen capture, so it never goes through the
    /// shader, and is put back above WinGlass's window (which is topmost too).
    /// </summary>
    public void SetCaptureExcluded(bool on)
    {
        _excludedFromCapture = on;
        if (_hwnd == IntPtr.Zero) return;
        if (!Native.SetWindowDisplayAffinity(_hwnd, on ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE))
            Log.Error($"[panel] could not {(on ? "exclude the panel from" : "return the panel to")} screen capture");
        if (on && _open)
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    /// <summary>Creates the window and the web UI once at startup, so the first open is instant.</summary>
    public async Task InitializeAsync()
    {
        // The panel waits off every screen, drawn and ready, so opening never waits for a first paint.
        WindowStartupLocation = WindowStartupLocation.Manual;
        ShowActivated = false;
        Left = Parked;
        Top = Parked;
        Show();
        // The web UI keeps its data in Sidebar's folder. A Sidebar that did not end cleanly can leave its WebView2
        // processes behind on that folder; a new start then cannot open it ("Value does not fall within the expected
        // range"). Those leftovers are ended and it is tried again; if that does not help, a fresh folder is used.
        var folder = System.IO.Path.Combine(AppPaths.DataDir, "WebView2");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, folder);
                await _web.EnsureCoreWebView2Async(env);
                break;
            }
            catch (Exception ex) when (attempt < 3 && WebView2Installed())
            {
                Log.Error($"[panel] WebView2 could not start (attempt {attempt}), trying again", ex);
                if (attempt == 1) EndLeftoverWebViews(folder);
                else folder = System.IO.Path.Combine(AppPaths.DataDir, "WebView2-" + DateTime.UtcNow.Ticks);
                await Task.Delay(500);
            }
            catch (Exception ex)
            {
                Log.Error("WebView2 could not start", ex);
                MessageBox.Show(WebView2Installed()
                        ? "Sidebar's panel could not start. Please start Sidebar again."
                        : "Sidebar needs the Microsoft Edge WebView2 Runtime.\nIt is part of Windows 11 and can be installed on Windows 10 from Microsoft.",
                    "Sidebar", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        try
        {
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
            if (!folder.EndsWith("WebView2")) Log.Info($"[panel] WebView2 runs on a fresh folder ({System.IO.Path.GetFileName(folder)})");
            DeleteOldWebViewFolders(folder);
        }
        catch (Exception ex) { Log.Error("[panel] web UI could not be set up", ex); }
    }

    private static bool WebView2Installed()
    {
        try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch { return false; }
    }

    /// <summary>Ends WebView2 processes still working on Sidebar's folder (left behind by a Sidebar that did not end cleanly).</summary>
    private static void EndLeftoverWebViews(string folder)
    {
        var ended = 0;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("msedgewebview2"))
        {
            using (p)
            {
                try
                {
                    var line = Native.CommandLineOf(p);
                    if (line is null || !line.Contains(folder, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    ended++;
                }
                catch { }
            }
        }
        Log.Info($"[panel] {ended} leftover WebView2 processes of an earlier Sidebar ended");
        if (ended > 0) Thread.Sleep(1000);
    }

    /// <summary>Fresh folders of earlier starts are removed once the panel runs (best effort).</summary>
    private static void DeleteOldWebViewFolders(string inUse)
    {
        try
        {
            foreach (var dir in System.IO.Directory.GetDirectories(AppPaths.DataDir, "WebView2-*"))
                if (!string.Equals(dir, inUse, StringComparison.OrdinalIgnoreCase))
                    try { System.IO.Directory.Delete(dir, true); } catch { }
        }
        catch { }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var msg = doc.RootElement.Clone();
            var type = msg.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "ready") _uiReady = true;
            if (type == "painted") { BeginSlideIn(); return; }
            MessageReceived?.Invoke(msg);
        }
        catch (Exception ex)
        {
            Log.Error("Bad message from the panel UI", ex);
        }
    }

    public void Send(object message)
    {
        if (_closingForGood || !_uiReady) return;
        try
        {
            if (_web.CoreWebView2 is null) return;
            _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, JsonOptions));
        }
        catch (InvalidOperationException) { } // Sidebar is ending: the web UI is already gone
        catch (System.Runtime.InteropServices.COMException) { }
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
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _xHidden, _top, _width, _height, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
        TakeFocus();
        _web.Focus();
        Send(new { type = "shown" });
        _openedAt = DateTime.UtcNow;
        // Slide once the page has painted (it answers "painted"), at the latest after 120 ms.
        _pendingSlide = true;
        _paintTimeout ??= CreatePaintTimeout();
        _paintTimeout.Stop();
        _paintTimeout.Start();
    }

    private void DelayTick(object? sender, EventArgs e)
    {
        _delayTimer?.Stop();
        BeginSlideIn();
    }

    private System.Windows.Threading.DispatcherTimer CreatePaintTimeout()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        timer.Tick += (_, _) => BeginSlideIn();
        return timer;
    }

    /// <summary>
    /// With Lossless Scaling running, the panel waits this long before it slides in: frame generation first puts its
    /// picture behind the game (Lossless Scaling is not made for anything lying over it), then the panel comes.
    /// </summary>
    public int SlideDelayMs { get; set; }

    /// <summary>The first setup: the panel stays when another window (the setup, a browser) takes the focus.</summary>
    public bool StayOpen { get; set; }
    private DateTime _openedAt;
    private System.Windows.Threading.DispatcherTimer? _delayTimer;

    private void BeginSlideIn()
    {
        _paintTimeout?.Stop();
        if (!_pendingSlide) return;
        var left = SlideDelayMs - (DateTime.UtcNow - _openedAt).TotalMilliseconds;
        if (left > 5)
        {
            _delayTimer ??= new System.Windows.Threading.DispatcherTimer();
            _delayTimer.Stop();
            _delayTimer.Interval = TimeSpan.FromMilliseconds(left);
            _delayTimer.Tick -= DelayTick;
            _delayTimer.Tick += DelayTick;
            _delayTimer.Start();
            return;
        }
        _pendingSlide = false;
        if (_open) StartSlide();
    }

    /// <summary>
    /// Brings the panel to the front for the keyboard. Windows only lets the foreground app hand on the focus
    /// (strictly so in Xbox mode), so the panel joins the input of the window in front for a moment.
    /// The controller and the mouse work either way: Sidebar reads the controller itself.
    /// </summary>
    private static readonly string[] Helpers =
        { "HWiNFO64", "HWiNFO32", "RTSS", "EncoderServer", "EncoderServer64", "RTSSHooksLoader", "RTSSHooksLoader64", "LosslessScaling", "LTMangoHudWindows", "WinGlass" };

    /// <summary>The process of the window in front if it is one Sidebar runs itself (or nothing is in front).</summary>
    private static string? HelperInFront()
    {
        var front = Native.GetForegroundWindow();
        if (front == IntPtr.Zero) return "no window";
        Native.GetWindowThreadProcessId(front, out var pid);
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            if (p.Id == Environment.ProcessId) return null;
            if (Helpers.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase)) return p.ProcessName;
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (path is not null && (path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase) ||
                                     path.StartsWith(AppPaths.DataDir, StringComparison.OrdinalIgnoreCase)))
                return p.ProcessName;
        }
        catch { }
        return null;
    }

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
        _pendingSlide = false;
        _paintTimeout?.Stop();
        OpenChanged?.Invoke(false);
        Send(new { type = "hidden" });
        StartSlide();
        if (returnFocus && _returnFocusTo != IntPtr.Zero && Native.IsWindow(_returnFocusTo))
            Native.SetForegroundWindow(_returnFocusTo);
    }

    /// <summary>
    /// Slides the panel in or out, one step per frame of the monitor: each step waits for Windows' compositor
    /// (DwmFlush), so the movement is as even as the screen's refresh rate. Runs on its own thread; the window
    /// only moves, its content is not drawn again.
    /// </summary>
    private void StartSlide()
    {
        var generation = ++_slideGeneration;
        var opening = _open;
        var from = opening ? _xHidden : CurrentX();
        var to = opening ? _xShown : _xHidden;
        var (hwnd, top) = (_hwnd, _top);
        var thread = new Thread(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (generation == _slideGeneration)
            {
                var t = Math.Min(1.0, clock.Elapsed.TotalMilliseconds / SlideMs);
                var eased = opening ? 1 - Math.Pow(1 - t, 3) : t * t * t; // decelerate in, accelerate out
                var x = (int)Math.Round(from + (to - from) * eased);
                Native.SetWindowPos(hwnd, IntPtr.Zero, x, top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                if (t >= 1) break;
                if (Native.DwmFlush() != 0) Thread.Sleep(4); // no compositor: about 250 steps per second
            }
            if (generation != _slideGeneration) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (generation != _slideGeneration) return;
                _slidingIn = false;
                if (_open) SlideInFinished?.Invoke();
                // Closed: wait off every screen, still drawn, so the next open starts at once.
                if (!_open) Native.SetWindowPos(_hwnd, IntPtr.Zero, Parked, Parked, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            });
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Panel slide" };
        thread.Start();
    }

    private int CurrentX()
    {
        Native.GetWindowRect(_hwnd, out var r);
        return r.Left == Parked ? _xHidden : r.Left;
    }

    public void Shutdown()
    {
        _closingForGood = true;
        base.Close();
    }
}
