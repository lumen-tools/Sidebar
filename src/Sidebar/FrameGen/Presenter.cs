// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sidebar.FrameGen;

/// <summary>How frames are shown: the settings of Lossless Scaling's output.</summary>
internal sealed record PresentOptions(
    string Sync,          // off (allow tearing), default (no tearing, no V-Sync), vsync, vsync2 (half), vsync3 (third)
    bool Gsync,           // G-Sync / FreeSync support: tearing allowed so the monitor follows the frames
    int MaxLatency,       // frames queued at most (1–10)
    string Scaling,       // a Scaler method
    float Sharpness,      // 0..1
    string ScaleMode,     // auto (fills the screen) or custom (Factor)
    string Fit,           // auto mode: "fit" (aspect ratio) or "stretch" (fullscreen)
    float Factor,         // custom mode: scale factor
    bool Hdr,             // HDR output (scRGB)
    bool DrawFps,         // the frame-rate counter at the top left
    string Display,       // output display (\\.\DISPLAYn), or "" for the game's monitor
    bool ExcludeFromCapture,
    string? LosslessDll,
    bool Ls1Performance);

/// <summary>
/// The window the frames are shown in: borderless, topmost, click-through (mouse, keyboard and controller go to the
/// game), never in the taskbar or Alt+Tab, covering the game's monitor like Lossless Scaling's window and below the
/// LT MangoHud overlay. It shows through its own flip-model swapchain (V-Sync, or tearing for VRR and lowest latency);
/// where Windows refuses that, through DirectComposition (always V-Sync).
/// </summary>
internal sealed class Presenter : IDisposable
{
    private const string ClassName = "SidebarFrameGen";
    private readonly ID3D11Device _d;
    private readonly ID3D11DeviceContext _c;
    private readonly PresentOptions _o;
    private readonly WndProc _proc; // kept alive for the window's lifetime
    private IntPtr _hwnd;
    public IntPtr Handle => _hwnd;

    private double _lastShow, _showMin = double.MaxValue, _showMax;
    private int _showCount;

    /// <summary>Shortest and longest time between two shown frames since the last call, and how many (for the log).</summary>
    public string TakeShowGaps()
    {
        var text = _showCount == 0 ? "no frames shown" : $"{_showCount} shown, {_showMin:0.0}-{_showMax:0.0} ms apart";
        text += _screenCount == 0 ? (_screenNote ?? ", on screen: no statistics yet")
                                  : $", on screen {_screenMin:0.0}-{_screenMax:0.0} ms apart, {_screenPresents} of {_showCount} reached the screen";
        _showMin = double.MaxValue; _showMax = 0; _showCount = 0;
        _screenMin = double.MaxValue; _screenMax = 0; _screenCount = 0; _screenPresents = 0;
        return text;
    }

    // When frames really reached the screen (DXGI frame statistics: the vertical blank each one was shown at), to
    // see whether the steady hand-over also gives a steady picture.
    private double _screenMin = double.MaxValue, _screenMax;
    private int _screenCount, _screenPresents;
    private uint _lastStatPresent;
    private long _lastStatQpc;
    private string? _screenNote;
    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiFrameStatistics { public uint PresentCount, PresentRefreshCount, SyncRefreshCount; public long SyncQpcTime, SyncGpuTime; }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFrameStatisticsFn(IntPtr self, out DxgiFrameStatistics stats);
    private GetFrameStatisticsFn? _getStats;

    private void TrackScreen()
    {
        try
        {
            if (_getStats is null)
            {
                var vtable = Marshal.ReadIntPtr(_swap.NativePointer);
                _getStats = Marshal.GetDelegateForFunctionPointer<GetFrameStatisticsFn>(Marshal.ReadIntPtr(vtable, 16 * IntPtr.Size));
            }
            var hr = _getStats(_swap.NativePointer, out var s);
            if (hr != 0) { _screenNote = $", on screen: no statistics (0x{hr:X8})"; return; }
            if (s.PresentCount == _lastStatPresent || s.SyncQpcTime == 0) return;
            if (_lastStatQpc != 0 && s.PresentCount > _lastStatPresent)
            {
                var frames = s.PresentCount - _lastStatPresent;
                var gap = (s.SyncQpcTime - _lastStatQpc) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames;
                _screenMin = Math.Min(_screenMin, gap); _screenMax = Math.Max(_screenMax, gap);
                _screenCount++; _screenPresents += (int)frames;
            }
            _lastStatPresent = s.PresentCount; _lastStatQpc = s.SyncQpcTime;
        }
        catch (Exception ex) { _screenNote = $", on screen: no statistics ({ex.GetType().Name})"; }
    }

    // The FPS counter as in Lossless Scaling: frames really counted over the last second (real frames from the
    // game, frames shown), the numbers updated twice a second. Worked out from each frame's distance to the last
    // one, both numbers twitched with every small variation although the frame rate was steady.
    private readonly System.Diagnostics.Stopwatch _fpsClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Queue<(double Time, long Real, long Shown)> _fpsSamples = new();
    private long _realFrames, _shownFrames;
    private double _fpsNextUpdate;
    private (double Real, double Shown) _fpsNow;

    /// <summary>One real frame arrived from the game, with the time the game presented it (for the FPS counter).</summary>
    public void CountRealFrame(TimeSpan gameTime)
    {
        _realFrames++;
        if (_lastGameTime is { } last)
        {
            var dt = (gameTime - last).TotalSeconds;
            if (dt > 0.001 && dt < 0.5) _intervals.Enqueue((_fpsClock.Elapsed.TotalSeconds, dt));
        }
        _lastGameTime = gameTime;
        while (_intervals.Count > 0 && _fpsClock.Elapsed.TotalSeconds - _intervals.Peek().At > 2.0) _intervals.Dequeue();
    }

    private TimeSpan? _lastGameTime;
    private readonly Queue<(double At, double Seconds)> _intervals = new();

    /// <summary>
    /// The counter as Lossless Scaling shows it, steady at a steady frame rate. The real frame rate comes from the
    /// game's own frame times over the last two seconds (frames / time from the first to the last), not from counting by the clock. The
    /// second number is the real one times the frames actually shown per real frame. Updated twice a second.
    /// </summary>
    private (double Real, double Shown) MeasuredFps()
    {
        var t = _fpsClock.Elapsed.TotalSeconds;
        if (t < _fpsNextUpdate) return _fpsNow;
        _fpsNextUpdate = t + 0.5;
        _fpsSamples.Enqueue((t, _realFrames, _shownFrames));
        while (_fpsSamples.Count > 1 && t - _fpsSamples.Peek().Time > 1.05) _fpsSamples.Dequeue();
        var first = _fpsSamples.Peek();
        var real = _realFrames - first.Real;
        if (_intervals.Count >= 3 && real > 0)
        {
            // The game's frames over the last second, by their own frame times: (frames - 1) / (time from the first to
            // the last). Counting by the clock made both numbers jump; leaving out long distances (1.4.5) showed 50
            // instead of 40 when a windowed game delivered its frames unevenly. Two seconds: over one, where the first and
            // last frame fall (up to a frame early or late in a windowed game) moved the number by 1 to 2.
            var seconds = _intervals.Sum(i => i.Seconds);
            var fps = seconds > 0 ? _intervals.Count / seconds : 0;
            var perReal = Math.Round((double)(_shownFrames - first.Shown) / real * 20) / 20; // frames shown per real frame
            _fpsNow = (Math.Round(fps), Math.Round(fps * perReal));
        }
        return _fpsNow;
    }
    private int _lastPresent = int.MinValue;
    public int LastPresent => _lastPresent;

    /// <summary>For the log: is the picture window shown, and does it lie above the game window?</summary>
    public string Placement(IntPtr game)
    {
        var visible = IsWindowVisible(_hwnd);
        var above = false;
        for (var h = GetWindow(game, 3 /* GW_HWNDPREV */); h != IntPtr.Zero; h = GetWindow(h, 3))
            if (h == _hwnd) { above = true; break; }
        GetWindowRect(_hwnd, out var r);
        var panelAbove = false;
        for (var h = GetWindow(_hwnd, 3 /* GW_HWNDPREV */); h != IntPtr.Zero && !panelAbove; h = GetWindow(h, 3))
        {
            GetWindowThreadProcessId(h, out var pid);
            panelAbove = pid == SidebarPid && IsWindowVisible(h) && GetWindowRect(h, out var pr) && pr.Left > -20000 && pr.Right - pr.Left > 50;
        }
        return $"{(visible ? "shown" : "NOT shown")}, {(above ? "above" : "BELOW")} the game, panel {(panelAbove ? "above it" : "not above it")}, {r.Right - r.Left}x{r.Bottom - r.Top} at {r.Left},{r.Top}, {(_hidden ? "behind other windows" : "on top")}";
    }
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    private IDXGISwapChain1 _swap = null!;
    private ID3D11RenderTargetView _rtv = null!;
    private IDCompositionDevice? _dcomp;
    private IDCompositionTarget? _target;
    private IDCompositionVisual? _visual;
    private bool _tearing;
    private readonly Scaler _scaler;
    private readonly Painter _painter;
    private RECT _monitor;
    private uint _interval;
    private bool _hidden;

    public string Description { get; private set; } = "";

    public Presenter(ID3D11Device device, IntPtr gameWindow, PresentOptions options)
    {
        _d = device;
        _c = device.ImmediateContext;
        _o = options;
        _monitor = OutputRect(gameWindow, options.Display);
        _proc = (hwnd, msg, wp, lp) => msg == 0x0084 /* WM_NCHITTEST */ ? new IntPtr(-1) /* HTTRANSPARENT */ : DefWindowProcW(hwnd, msg, wp, lp);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = ClassName,
        };
        RegisterClassExW(ref wc);

        using var dxgiDevice = device.QueryInterface<IDXGIDevice1>();
        dxgiDevice.MaximumFrameLatency = (uint)Math.Clamp(options.MaxLatency, 1, 16);
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var tearingSupported = false;
        try
        {
            using var f5 = factory.QueryInterfaceOrNull<IDXGIFactory5>();
            tearingSupported = f5 is not null && f5.PresentAllowTearing;
        }
        catch { }

        int w = Width, h = Height;
        var format = options.Hdr ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;
        _interval = options.Sync switch { "vsync" => 1u, "vsync2" => 2u, "vsync3" => 3u, _ => 0u };
        // Through the compositor (DirectComposition), as Lossless Scaling's picture is, unless tearing or G-Sync is
        // wanted. PresentMon (20.12.2026) showed the difference: with Sidebar's own full-screen swapchain (shown as a
        // hardware plane, "independent flip") Windows took the game's window for covered and put only 11-18 of its 40
        // frames a second together (the rest never composed), while under Lossless Scaling every game frame was
        // composed (40 of 40, the compositor running 99 times a second). Frames the compositor skips reach the capture
        // late or not at all: the game frames came 12-50 ms apart, and the picture shook however evenly it was shown.
        var wantTearing = _interval == 0 && (options.Sync == "off" || options.Gsync) && tearingSupported;
        try
        {
            // Own swapchain on the window: what allows tearing and VRR.
            _hwnd = CreateOutputWindow(false);
            _tearing = wantTearing;
            // Not fully opaque (254 of 255) unless tearing/G-Sync is wanted: Windows then has to blend the picture over
            // the game and keeps composing the game's window, instead of showing the picture as a hardware plane
            // ("independent flip") and treating the game as covered. A DirectComposition swapchain (1.4.19) was
            // promoted to that plane all the same: PresentMon still showed "Independent Flip" and the game's frames
            // not composed. The 1/255 of the game below is invisible (the same picture, a fraction of a frame older).
            if (!_tearing) SetLayeredWindowAttributes(_hwnd, 0, 254, 2 /* LWA_ALPHA */);
            _swap = factory.CreateSwapChainForHwnd(device, _hwnd, new SwapChainDescription1
            {
                Width = (uint)w, Height = (uint)h, Format = format,
                SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 3, Scaling = Scaling.None, SwapEffect = SwapEffect.FlipDiscard, AlphaMode = AlphaMode.Ignore,
                Flags = _tearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None,
            });
            factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);
            StartVBlankClock();
            Description = $"window swapchain, sync {options.Sync}{(options.Gsync ? " + G-Sync" : "")}, tearing {(_tearing ? "allowed" : "off")}, max latency {options.MaxLatency}";
        }
        catch (Exception ex)
        {
            if (ex is not CompositionWanted) Log.Error("[frame-gen] own swapchain refused, using the compositor", ex);
            if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
            _tearing = false;
            _hwnd = CreateOutputWindow(true);
            _swap = factory.CreateSwapChainForComposition(device, new SwapChainDescription1
            {
                Width = (uint)w, Height = (uint)h, Format = format,
                SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 3, Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore,
            });
            _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            _dcomp.CreateTargetForHwnd(_hwnd, true, out _target).CheckError();
            _visual = _dcomp.CreateVisual();
            _visual.SetContent(_swap);
            _target!.SetRoot(_visual);
            _dcomp.Commit();
            _vblankPeriod = 1.0 / RefreshRate(_hwnd); // the monitor's refresh rate; the compositor's beat gives the phase
            StartVBlankClock();
            Description = $"compositor overlay (as Lossless Scaling), sync {options.Sync}, max latency {options.MaxLatency}";
        }
        if (options.Hdr)
        {
            // HDR: linear scRGB, as Windows Graphics Capture and Desktop Duplication deliver it in 16-bit float.
            try
            {
                using var swap3 = _swap.QueryInterface<IDXGISwapChain3>();
                swap3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
                Description += ", HDR";
            }
            catch (Exception ex) { Log.Error("[frame-gen] HDR colour space refused", ex); }
        }
        _rtv = CreateRtv();
        _scaler = new Scaler(device, options.Scaling, options.Sharpness, options.LosslessDll, options.Ls1Performance, options.Hdr);
        _painter = new Painter(device);
        Description += $", scaling {_scaler.Method}";

        // Hidden from screen capture (and from DXGI capture, so Sidebar never captures its own frames), as Lossless Scaling does.
        if (options.ExcludeFromCapture) SetWindowDisplayAffinity(_hwnd, 0x11 /* WDA_EXCLUDEFROMCAPTURE */);
        ShowWindow(_hwnd, 4 /* SW_SHOWNOACTIVATE */);
        KeepBelowOverlay();
    }

    private int Width => _monitor.Right - _monitor.Left;
    private int Height => _monitor.Bottom - _monitor.Top;

    private IntPtr CreateOutputWindow(bool composition)
    {
        uint exStyle = 0x8 /* TOPMOST */ | 0x80000 /* LAYERED */ | 0x20 /* TRANSPARENT */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */;
        if (composition) exStyle |= 0x00200000; // NOREDIRECTIONBITMAP
        var hwnd = CreateWindowExW(exStyle, ClassName, "Sidebar Frame Generation", 0x80000000 /* POPUP */,
            _monitor.Left, _monitor.Top, Width, Height, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException("frame generation window could not be created");
        SetLayeredWindowAttributes(hwnd, 0, 255, 2 /* LWA_ALPHA */);
        return hwnd;
    }

    private ID3D11RenderTargetView CreateRtv()
    {
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        return _d.CreateRenderTargetView(back);
    }

    /// <summary>Sidebar's process: its panel always stays above the picture.</summary>
    public uint SidebarPid { get; set; }

    /// <summary>
    /// Sidebar runs with uiAccess: its panel lives in a band above all normal windows, so the picture needs no place
    /// below it. Inserting it "below" a window of another band put it somewhere under the game instead.
    /// </summary>
    public bool PanelInOwnBand { get; set; }

    /// <summary>
    /// Stays topmost, but below the LT MangoHud overlay (the numbers are drawn above the frames) and below Sidebar's
    /// panel: re-raising itself to the very top a few times a second put the picture over the panel, which then
    /// seemed not to open.
    /// </summary>
    public void KeepBelowOverlay()
    {
        var overlay = FindWindowW("SidebarOverlayWindow", null);
        var above = overlay != IntPtr.Zero ? overlay : PanelInOwnBand ? IntPtr.Zero : PanelWindow();
        SetWindowPos(_hwnd, above != IntPtr.Zero ? above : new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
            0x0001 | 0x0002 | 0x0010 /* NOSIZE | NOMOVE | NOACTIVATE */);
    }

    /// <summary>
    /// Is Sidebar's panel out (on a screen or at its edge, about to slide in)? Closed, it waits parked far off every
    /// screen.
    /// </summary>
    public bool PanelOut()
    {
        if (SidebarPid == 0) return false;
        var found = false;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == SidebarPid && IsWindowVisible(h) && GetWindowRect(h, out var r)
                && r.Right - r.Left > 50 && r.Left > -20000 && r.Top > -20000)
            {
                found = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Sidebar's panel: a visible topmost window of Sidebar's process.</summary>
    private IntPtr PanelWindow()
    {
        if (SidebarPid == 0) return IntPtr.Zero;
        var found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == SidebarPid && IsWindowVisible(h) && (GetWindowLongW(h, -20 /* GWL_EXSTYLE */) & 0x8 /* TOPMOST */) != 0)
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);

    /// <summary>
    /// Hides or shows the output (Multi display mode off: Lossless Scaling stops showing while another window,
    /// other than Sidebar's panel, is in front).
    /// </summary>
    public void SetVisible(bool visible)
    {
        if (visible == !_hidden) return;
        _hidden = !visible;
        // Never hidden or faded: once the window was hidden (1.2.13) or made see-through (1.2.21), Windows did not
        // show its frames again (the FPS counter showed for a second, then only the game). The window stays as it
        // is and only changes its place: behind every window while another program is in front, back on top after.
        if (visible) KeepBelowOverlay();
        else SetWindowPos(_hwnd, new IntPtr(1) /* HWND_BOTTOM */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* NOSIZE | NOMOVE | NOACTIVATE */);
    }

    public bool Hidden => _hidden;

    /// <summary>The output monitor, for "Resize before scaling".</summary>
    public (int Left, int Top, int Width, int Height) Monitor => (_monitor.Left, _monitor.Top, Width, Height);

    /// <summary>Follows the game to another monitor or resolution.</summary>
    public void Track(IntPtr gameWindow)
    {
        var m = OutputRect(gameWindow, _o.Display);
        if (m.Left == _monitor.Left && m.Top == _monitor.Top && m.Right == _monitor.Right && m.Bottom == _monitor.Bottom) return;
        _monitor = m;
        SetWindowPos(_hwnd, IntPtr.Zero, m.Left, m.Top, Width, Height, 0x0004 | 0x0010 /* NOZORDER | NOACTIVATE */);
        _rtv.Dispose();
        _swap.ResizeBuffers(0, (uint)Width, (uint)Height, Format.Unknown, _tearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None);
        _rtv = CreateRtv();
    }

    /// <summary>The refresh rate in Hz of the monitor a window is on (for the adaptive target and the FPS limit).</summary>
    public static int RefreshRate(IntPtr window)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfoW(MonitorFromWindow(window, 2), ref info)) return 60;
        var mode = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        return EnumDisplaySettingsW(info.szDevice, -1 /* ENUM_CURRENT_SETTINGS */, ref mode) && mode.dmDisplayFrequency > 1 ? mode.dmDisplayFrequency : 60;
    }

    /// <summary>
    /// Shows a frame (<paramref name="sw"/> × <paramref name="sh"/>). Without scaling it sits where the game window is;
    /// with scaling it fills the monitor (keeping the aspect ratio, whole factors for integer scaling, or stretched).
    /// </summary>
    public void Show(ID3D11ShaderResourceView frame, int sw, int sh, IntPtr gameWindow, CaptureOptions capture, (double Real, double Shown)? fps = null)
    {
        int x, y, w, h;
        if (_scaler.Method == "none")
        {
            // Not scaled: the frame sits exactly where the game content is.
            var content = WindowGeometry.Content(gameWindow, capture);
            (x, y, w, h) = (content.Left - _monitor.Left, content.Top - _monitor.Top, sw, sh);
        }
        else if (_o.ScaleMode == "custom")
        {
            // Custom: the factor as set, centred on the output.
            var f = Math.Clamp(_o.Factor, 1f, 10f);
            if (_scaler.Method == "integer") f = MathF.Max(1, MathF.Floor(f));
            w = (int)Math.Round(sw * f);
            h = (int)Math.Round(sh * f);
            (x, y) = ((Width - w) / 2, (Height - h) / 2);
        }
        else if (_o.Fit == "stretch" && _scaler.Method != "integer")
            (x, y, w, h) = (0, 0, Width, Height); // Auto, Fullscreen
        else
        {
            // Auto, Aspect ratio: as large as the output allows, black bars around.
            var scale = Math.Min(Width / (double)sw, Height / (double)sh);
            if (_scaler.Method == "integer") scale = Math.Max(1, Math.Floor(scale));
            w = (int)Math.Round(sw * scale);
            h = (int)Math.Round(sh * scale);
            (x, y) = ((Width - w) / 2, (Height - h) / 2);
        }

        _c.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 1));
        _scaler.Draw(frame, sw, sh, _rtv, x, y, w, h);
        _shownFrames++;
        var nowShow = _fpsClock.Elapsed.TotalMilliseconds;
        if (_lastShow > 0) { var gap = nowShow - _lastShow; _showMin = Math.Min(_showMin, gap); _showMax = Math.Max(_showMax, gap); _showCount++; }
        _lastShow = nowShow;
        if (_o.DrawFps && fps is not null) { var (real, shown) = MeasuredFps(); if (real > 0) _painter.Fps(_rtv, Width, Height, real, shown); }
        var result = _swap.Present(SyncOverride ?? _interval, _tearing ? PresentFlags.AllowTearing : PresentFlags.None);
        TrackScreen();
        // For the log: a picture that never reaches the screen shows up here (occluded, device lost, refused).
        if (result.Code != _lastPresent)
        {
            _lastPresent = result.Code;
            Log.Info($"[frame-gen] present: 0x{result.Code:X8}{(result.Code == 0 ? " (ok)" : result.Code == 0x087A0001 ? " (occluded: Windows does not show the picture)" : "")}");
        }
    }

    public Painter Painter => _painter;

    /// <summary>Keeps the window responsive (it never takes input, but Windows still sends it messages).</summary>
    public static void Pump()
    {
        while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1 /* PM_REMOVE */))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    /// <summary>The output display: the one chosen ("Output display"), or the game's monitor.</summary>
    private static RECT OutputRect(IntPtr window, string display)
    {
        if (!string.IsNullOrEmpty(display))
        {
            RECT? found = null;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (mon, _, _, _) =>
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfoW(mon, ref info) && string.Equals(info.szDevice, display, StringComparison.OrdinalIgnoreCase)) found = info.rcMonitor;
                return true;
            }, IntPtr.Zero);
            if (found is { } r) return r;
        }
        return MonitorRect(window);
    }

    /// <summary>All displays: device name, size and whether it is the primary one (for "Output display").</summary>
    public static List<(string Device, int Width, int Height, bool Primary)> Displays()
    {
        var list = new List<(string, int, int, bool)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (mon, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(mon, ref info))
                list.Add((info.szDevice, info.rcMonitor.Right - info.rcMonitor.Left, info.rcMonitor.Bottom - info.rcMonitor.Top, (info.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    private static RECT MonitorRect(IntPtr window)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        GetMonitorInfoW(MonitorFromWindow(window, 2), ref info);
        return info.rcMonitor;
    }

    /// <summary>The window's visible bounds without the invisible resize border: the area capture returns.</summary>
    private static RECT FrameBounds(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) == 0) return r;
        GetWindowRect(window, out r);
        return r;
    }

    // The screen's vertical blanks, measured (IDXGIOutput::WaitForVBlank on the swapchain's screen), so each frame can
    // be handed over half a refresh before the blank it is meant for. PresentMon showed on 20.12.2026 that frames
    // handed over a steady 8.3 ms apart reached a 240 Hz screen 4, 8 or 12 ms apart (1, 2 or 3 blanks, only half of
    // them at the right one): the hand-over moment fell near a blank and slipped to either side of it.
    private long _vblankQpc;      // the last blank, Stopwatch ticks
    private double _vblankPeriod; // seconds, 0 = not known yet
    private volatile bool _vblankStop;
    private bool _vblankStarted;
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetContainingOutputFn(IntPtr self, out IntPtr output);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WaitForVBlankFn(IntPtr self);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    private sealed class CompositionWanted : Exception { }

    private void StartVBlankClock()
    {
        if (_tearing || _hwnd == IntPtr.Zero || _vblankStarted) return; // tearing / G-Sync: no blank to meet
        _vblankStarted = true;
        new Thread(() =>
        {
            IntPtr output = IntPtr.Zero;
            try
            {
                var vt = Marshal.ReadIntPtr(_swap.NativePointer);
                var getOutput = Marshal.GetDelegateForFunctionPointer<GetContainingOutputFn>(Marshal.ReadIntPtr(vt, 15 * IntPtr.Size));
                WaitForVBlankFn? wait = null;
                if (getOutput(_swap.NativePointer, out output) == 0 && output != IntPtr.Zero)
                    wait = Marshal.GetDelegateForFunctionPointer<WaitForVBlankFn>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(output), 10 * IntPtr.Size));
                else output = IntPtr.Zero; // a compositor swapchain has no screen of its own: the compositor's beat
                long last = 0;
                while (!_vblankStop)
                {
                    var hr = wait is not null ? wait(output) : DwmFlush();
                    if (hr != 0) { Thread.Sleep(100); last = 0; continue; }
                    var now = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (last != 0 && wait is not null) // the compositor's beat only gives the phase, not the period
                    {
                        var p = (now - last) / (double)System.Diagnostics.Stopwatch.Frequency;
                        // a blank left out (busy thread) shows as twice the period: count it as two
                        var n = Math.Max(1, Math.Round(p / (_vblankPeriod > 0 ? _vblankPeriod : p)));
                        p /= n;
                        if (p > 0.002 && p < 0.05) _vblankPeriod = _vblankPeriod > 0 ? 0.98 * _vblankPeriod + 0.02 * p : p;
                    }
                    Interlocked.Exchange(ref _vblankQpc, now);
                    last = now;
                }
            }
            catch (Exception ex) { Log.Info($"[frame-gen] screen blanks not measurable ({ex.GetType().Name}): frames handed over by the clock only"); }
            finally { if (output != IntPtr.Zero) Marshal.Release(output); }
        }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "vblank" }.Start();
    }

    /// <summary>
    /// When to hand a frame over so that it is shown at the screen blank nearest to the wanted time: half a refresh
    /// before that blank (seconds on the same Stopwatch time base as Stopwatch.GetTimestamp). Returns the wanted
    /// time itself while the blanks are not known.
    /// </summary>
    /// <summary>Screen refreshes per second as measured, 0 while not known.</summary>
    public double MeasuredRefresh => _vblankPeriod > 0 ? 1 / _vblankPeriod : 0;

    /// <summary>When set, frames are queued with this many screen refreshes each (Windows paces them).</summary>
    public uint? SyncOverride { get; set; }

    public bool Tearing => _tearing;

    public double HandOverFor(double wantedQpcSeconds)
    {
        var period = _vblankPeriod;
        var last = Interlocked.Read(ref _vblankQpc);
        if (period <= 0 || last == 0) return wantedQpcSeconds;
        var lastSec = last / (double)System.Diagnostics.Stopwatch.Frequency;
        var blank = lastSec + Math.Round((wantedQpcSeconds - lastSec) / period) * period;
        return blank - period * 0.5;
    }

    public void Dispose()
    {
        _vblankStop = true;
        _painter.Dispose();
        _scaler.Dispose();
        _rtv.Dispose();
        _visual?.Dispose();
        _target?.Dispose();
        _dcomp?.Dispose();
        _swap.Dispose();
        DestroyWindow(_hwnd);
    }

    // ---------- Win32 ----------
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string? name);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr mon, ref MONITORINFOEX info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string device, int mode, ref DEVMODE dm);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
}
