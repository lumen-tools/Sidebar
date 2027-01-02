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
    private bool _openedOverGame; // the game was in front when the panel opened

    // The panel lies over a full screen game without becoming the active window: the game would minimize itself.
    private PanelInput? _input;
    /// <summary>Keys the panel's own shortcut needs.</summary>
    public Func<uint, bool>? ShortcutKey { get; set; }

    /// <summary>
    /// Whether the panel opens without taking the focus: over every game that fills the screen, whatever it calls that
    /// (borderless, full screen, exclusive), as long as the panel can be seen there. Only a game that really owns the
    /// screen would hide it: that one is minimized first (MinimizeThenOpen). In doubt the panel takes the focus.
    /// </summary>
    private bool WithoutFocus(IntPtr game, Native.RECT screen)
    {
        _ownsScreen = false;
        if (!_openedOverGame || !Native.GetWindowRect(game, out var r)) return false;
        if (r.Left > screen.Left || r.Top > screen.Top || r.Right < screen.Right || r.Bottom < screen.Bottom) return false;
        var seems = FullScreen.SeemsExclusive();
        var owned = FullScreen.Owned(ShaderInput.DisplayOf(game));
        // It has minimized itself under the panel before, or Windows does not say: the orderly way, never by surprise.
        _ownsScreen = owned == true || seems && (owned is null || _wentDown == Native.PidOf(game));
        Log.Info($"[panel] full screen game: takes itself for exclusive {seems}, really owns the screen {(owned is null ? "unknown" : owned)} (0x{FullScreen.LastStatus:X8})");
        if (PadReachesGame?.Invoke(game) == true)
        {
            // With the game in front it would get the controller too (always in Xbox mode). So the panel takes the focus as
            // ever; a game that cannot stand that is minimized in the orderly way, and comes back.
            Log.Info("[panel] the controller cannot be kept from a game in front: the panel takes the focus");
            _ownsScreen |= seems;
            return false;
        }
        return owned == false && !_ownsScreen;
    }

    /// <summary>A controller is there, and Sidebar cannot hide it from this game (by its window).</summary>
    public Func<IntPtr, bool>? PadReachesGame { get; set; }

    /// <summary>The controller is used: the mouse pointer goes until the mouse is moved again.</summary>
    public void HidePointer() => _input?.HidePointer();

    private uint _wentDown; // the running game (pid) that minimized itself although the panel did not take the focus

    /// <summary>Lossless Scaling's picture lies over the game (or is about to). Closed by CloseScaling, which waits for it.</summary>
    public Func<bool>? Scaling { get; set; }
    public Func<Task>? CloseScaling { get; set; }

    /// <summary>
    /// With Lossless Scaling's picture over it, nobody can tell whether the game owns the screen, and the game takes it (or
    /// minimizes itself) the moment that picture goes. So that goes first, and the panel decides once things have settled.
    /// </summary>
    private async void ClearThenOpen(IntPtr game)
    {
        _minimizing = true;
        try
        {
            Log.Info("[panel] exclusive full screen with Lossless Scaling over it: that is closed first");
            if (CloseScaling is not null) await CloseScaling();
            var since = Environment.TickCount64;
            while (Environment.TickCount64 - since < 300 && !Native.IsIconic(game) && FullScreen.Owned(ShaderInput.DisplayOf(game)) != true) await Task.Delay(50);
        }
        catch (Exception ex) { Log.Error("[panel] Lossless Scaling could not be closed first", ex); }
        finally { _minimizing = false; }
        if (Native.IsWindow(game) && Native.IsIconic(game))
        {
            Log.Info("[panel] the game has minimized itself meanwhile");
            _minimizedGame = game;
            Open(game, screenIsFree: true);
        }
        else Open(game, screenIsFree: false, cleared: true);
        _settledAt = Environment.TickCount64;
    }

    /// <summary>
    /// The game lost the focus, or is minimized, although the panel did not take it. Left with Alt + Tab or the Windows
    /// key: the panel closes. Gone by itself: the panel stays, now as a normal window, and brings it back when it closes.
    /// </summary>
    private async void GameWentAway()
    {
        if (_handlingAway) return;
        _handlingAway = true;
        try
        {
            var leaves = _input?.UserLeaves == true;
            // The focus goes first, the window a moment later.
            for (var i = 0; i < 12 && !leaves && _open && !Native.IsIconic(_returnFocusTo) && Native.IsWindow(_returnFocusTo); i++) await Task.Delay(50);
            if (!_open || _input is null) return;
            if (leaves || !Native.IsIconic(_returnFocusTo))
            {
                Log.Info($"[panel] closed: the focus went to {ForegroundName()}");
                Close(returnFocus: false);
                return;
            }
            Log.Info("[panel] the game has minimized itself: it comes back when the panel closes");
            _minimizedGame = _returnFocusTo;
            _wentDown = Native.PidOf(_returnFocusTo);
            EndInput();
            _graceUntil = DateTime.UtcNow + TimeSpan.FromSeconds(1); // Windows still picks the next window
            TakeFocus();
            _web.Focus();
            _lastFront = Native.GetForegroundWindow();
        }
        finally { _handlingAway = false; }
    }
    private bool _handlingAway;

    /// <summary>
    /// The panel has the focus and the game minimizes itself because of that: Windows then brings some other window to the
    /// front, which is not the user leaving the panel. The panel takes the focus back, and the game comes up with its closing.
    /// </summary>
    private bool GameWentDownNow()
    {
        if (!_openedOverGame || _minimizedGame != IntPtr.Zero || !Native.IsIconic(_returnFocusTo) || Leaving() || (GetAsyncKeyState(1) & 0x8000) != 0) return false;
        Log.Info($"[panel] the game has minimized itself, {ForegroundName()} came to the front: the panel stays");
        _minimizedGame = _returnFocusTo;
        _graceUntil = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        TakeFocus();
        _lastFront = Native.GetForegroundWindow();
        return true;
    }

    /// <summary>
    /// The focus for the game. Windows sometimes refuses it to a program that got the focus itself without a key or click
    /// of the user: then the panel joins the game's input for a moment, as in TakeFocus.
    /// </summary>
    internal static void GiveFocus(IntPtr game)
    {
        Native.SetForegroundWindow(game);
        if (Native.GetForegroundWindow() == game || IsHungAppWindow(game)) return;
        var (own, theirs) = (Native.GetCurrentThreadId(), Native.GetWindowThreadProcessId(game, out _));
        if (theirs == 0 || theirs == own || !Native.AttachThreadInput(own, theirs, true)) return;
        try { Native.SetForegroundWindow(game); Native.BringWindowToTop(game); }
        finally { Native.AttachThreadInput(own, theirs, false); }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);

    private bool _ownsScreen;       // the game really is in exclusive full screen
    private bool _restoring;        // it is on its way back
    private IntPtr _restoredGame;   // the one that is (or was last)
    private long _pressedAt = long.MinValue / 2, _settledAt = long.MinValue / 2;

    /// <summary>
    /// A press of the shortcut that must not count: while a game minimizes or comes back, people press again and again.
    /// All of that is one wish to open the panel. Also right after it, until the pressing has stopped for a moment.
    /// </summary>
    public bool IgnoresPress()
    {
        var now = Environment.TickCount64;
        var ignored = _minimizing || _restoring || now - _settledAt < 5000 && now - Math.Max(_pressedAt, _settledAt) < 800;
        if (ignored) _pressedAt = now;
        return ignored;
    }

    private bool _minimizing;       // it was asked to minimize itself, the panel comes when it has
    private IntPtr _minimizedGame;  // minimized by the panel in an orderly way: restored once when it closes

    /// <summary>
    /// A game that owns the screen is asked to minimize itself, as from the taskbar, and the panel comes only when the
    /// screen is free and has settled. Taking the focus while the game still changes the display mode made games crash.
    /// </summary>
    private async void MinimizeThenOpen(IntPtr game)
    {
        _minimizing = true;
        try
        {
            Log.Info("[panel] the game owns the screen: it is asked to minimize itself, then the panel opens");
            PostMessageW(game, 0x0112 /* WM_SYSCOMMAND */, 0xF020 /* SC_MINIMIZE */, IntPtr.Zero);
            var since = Environment.TickCount64;
            while (Environment.TickCount64 - since < 4000 && Native.IsWindow(game)
                   && !(Native.IsIconic(game) && FullScreen.Owned(ShaderInput.DisplayOf(game)) != true)) await Task.Delay(50);
            await Task.Delay(300); // the display mode, the taskbar
            _minimizedGame = Native.IsWindow(game) && Native.IsIconic(game) ? game : IntPtr.Zero;
            Log.Info($"[panel] the game is {(_minimizedGame != IntPtr.Zero ? "minimized" : "still there")} after {Environment.TickCount64 - since} ms");
        }
        finally { _minimizing = false; }
        Open(game, screenIsFree: true);
        _settledAt = Environment.TickCount64;
    }

    /// <summary>The panel is gone: the game comes back once. If it did not, once more, and then it is left alone.</summary>
    private async void RestoreMinimized(IntPtr game, bool unlessElsewhere)
    {
        _keepGeneration++; // nobody else pulls at the focus meanwhile
        _restoring = true;
        _restoredGame = game;
        await Task.Delay(SlideMs + 150);
        if (unlessElsewhere && UserIsElsewhere())
        {
            Log.Info($"[panel] the game stays minimized: {ForegroundName()} is in front");
            _restoring = false;
            LetGo();
            return;
        }
        for (var attempt = 1; attempt <= 2 && !_open && Native.IsWindow(game) && Native.IsIconic(game); attempt++)
        {
            Log.Info($"[panel] the game is restored{(attempt > 1 ? " (once more)" : "")}");
            Native.AllowSetForegroundWindow((int)Native.PidOf(game));
            Native.ShowWindowAsync(game, 9 /* SW_RESTORE */);
            Native.SetForegroundWindow(game);
            var since = Environment.TickCount64;
            while (Environment.TickCount64 - since < 3000 && Native.IsIconic(game)) await Task.Delay(50);
            if (!Native.IsIconic(game) && Native.GetForegroundWindow() != game) GiveFocus(game);
            // Down again right away, and not by the user: that is what the second try is for.
            for (var i = 0; i < 20 && !_open && !Native.IsIconic(game); i++) await Task.Delay(50);
            if (Leaving()) break;
        }
        Log.Info($"[panel] the game is {(Native.IsWindow(game) && Native.IsIconic(game) ? "still minimized" : "back")}, in front: {ForegroundName()}");
        await Task.Delay(300);
        _restoring = false;
        LetGo();
        _settledAt = Environment.TickCount64;
    }

    /// <summary>The game kept the focus, the panel is gone: if the game is down (or goes down now) without the user, it comes back.</summary>
    private async void SeeThatGameIsUp(IntPtr game)
    {
        for (var i = 0; i < 12 && !_open; i++)
        {
            if (Leaving() || !Native.IsWindow(game)) return;
            if (Native.IsIconic(game)) { RestoreMinimized(game, unlessElsewhere: true); return; }
            if (Native.GetForegroundWindow() == IntPtr.Zero) { Log.Once("panel-nobody", "[panel] no window was in front: the game gets the focus"); Native.SetForegroundWindow(game); }
            await Task.Delay(50);
        }
    }

    private static bool Leaving() => ((GetAsyncKeyState(0x12) | GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) & 0x8000) != 0;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    /// <summary>The user has gone to another program (or the taskbar). The bare desktop does not count, nor Sidebar's own helpers.</summary>
    private static bool UserIsElsewhere()
    {
        var front = Native.GetForegroundWindow();
        return front != IntPtr.Zero && Native.PidOf(front) != (uint)Environment.ProcessId && Native.ClassOf(front) is not ("Progman" or "WorkerW") && HelperInFront() is null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    /// <summary>Desktop Mode in Xbox mode: the page of the closed panel goes on as if it were in front, or it is given no controller.</summary>
    public async void KeepPageAwake(bool on)
    {
        if (!on && !_awake) return;
        _awake = on;
        if (!on && _open) return; // the open panel decides itself
        try { if (_web.CoreWebView2 is { } core) await core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", on ? "{\"enabled\":true}" : "{\"enabled\":false}"); }
        catch (Exception ex) { Log.Once("panel-awake", "[panel] the page could not be kept awake: " + ex.Message); }
    }
    private bool _awake;

    /// <summary>A dialog of Windows needs the focus: from here on the panel is an active window like any other.</summary>
    private void EndInput()
    {
        if (_overView) { _overView = false; PadKeys.ForPanel = false; SetNoActivate(false); } // a dialog: the view closes with it
        if (_input is null) return;
        _input.Dispose();
        _input = null;
        if (_awake && !_open) KeepPageAwake(true); // it was switched off with the input
        SetNoActivate(false);
        if (_open) LetThrough(false); // it goes on as a normal window; closing, it stays so until it is off the screen
    }

    /// <summary>
    /// A game in (seemingly) exclusive full screen is thrown out of it by Windows, and loses the focus, as soon as any
    /// window lies over it, however small - except one that lets the mouse through (WS_EX_TRANSPARENT). The panel gets the
    /// mouse from InputGuard there and does not need to be hit. The flag must be set before the panel comes onto the screen
    /// and may go only once it is off it again.
    /// </summary>
    private void LetThrough(bool on)
    {
        if (on == _letsThrough) return;
        _letsThrough = on;
        var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(on ? ex | Native.WS_EX_TRANSPARENT : ex & ~(long)Native.WS_EX_TRANSPARENT));
    }
    private bool _letsThrough;

    private void SetNoActivate(bool on)
    {
        var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(on ? ex | Native.WS_EX_NOACTIVATE : ex & ~Native.WS_EX_NOACTIVATE));
    }

    /// <summary>
    /// The closed panel is never hidden, only off every screen. So Windows took it for the next program when the one in front
    /// was closed or minimized, or the task view went: then an unseen window had the focus, and the controller and the keyboard
    /// seemed dead. WS_EX_NOACTIVATE keeps Windows from choosing it; it is set whenever the panel is closed. If it has the focus
    /// all the same, the next program gets it, else the desktop. (Hiding the panel for a moment did not make Windows do that.)
    /// </summary>
    private void LetGo()
    {
        if (_open || _dialogOpen || _minimizing || _restoring || _waitsForFocus != IntPtr.Zero || Native.GetForegroundWindow() != _hwnd) return;
        var next = NextProgram();
        var desktop = next == IntPtr.Zero;
        if (desktop) next = Native.GetShellWindow();
        if (Native.GetForegroundWindow() != _hwnd) return; // the user was faster
        if (next != IntPtr.Zero) GiveFocus(next);
        Log.Info($"[panel] closed, but it had the focus{(desktop ? ", no program is there" : "")}{(RealPad.InXboxMode ? " (Xbox mode)" : "")}: now in front: {ForegroundName()}");
    }

    /// <summary>The first window of another program that is to be seen, from the front to the back. Zero if there is none.</summary>
    private IntPtr NextProgram()
    {
        const long never = Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT; // overlays, too
        var h = _hwnd;
        for (var i = 0; i < 500 && (h = GetWindow(h, 2 /* GW_HWNDNEXT */)) != IntPtr.Zero; i++)
        {
            if (!IsWindowVisible(h) || Native.IsIconic(h) || !IsWindowEnabled(h) || (Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64() & never) != 0) continue;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0) continue;
            if (!Native.GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top || Native.MonitorFromWindow(h, 0) == IntPtr.Zero) continue; // off every screen
            if (Native.PidOf(h) == (uint)Environment.ProcessId || Native.IsWindowsOwn(h) || HelperOf(h) is not null) continue;
            return h;
        }
        return IntPtr.Zero;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);

    /// <summary>It got the focus although it is closed. A moment later: whoever gives it back to a game goes first.</summary>
    private async void LetGoSoon()
    {
        await Task.Delay(300);
        LetGo();
    }

    /// <summary>The game's present window (it can make a new one while the panel is out).</summary>
    public Func<IntPtr>? GameWindow { get; set; }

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
        Background = new SolidColorBrush(Color.FromRgb(0x10, 0x17, 0x1f));
        Width = PanelWidthDip;
        Height = 800;
        Left = -32000; // created off screen; only ever shown through Open()
        Top = -32000;
        Content = _web;
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x10, 0x17, 0x1f);

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            // Tool window: never in Alt+Tab or the taskbar.
            var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex = (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW; // see LetGo
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
            if (_excludedFromCapture) SetCaptureExcluded(true);
        };
        Activated += (_, _) => { if (!_open) LetGoSoon(); };
        Deactivated += (_, _) =>
        {
            if (!_open || _slidingIn || _dialogOpen || StayOpen) return;
            // Decided a moment later, once Windows has set the new foreground window.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (!_open || IsActive) return;
                // Taken away by a helper and already given back: still the panel, only WPF does not know it yet.
                if (Native.GetForegroundWindow() == _hwnd) { Activate(); return; }
                if (InStartGrace() || GameWentDownNow()) return;
                var helper = HelperInFront();
                if (helper is not null)
                {
                    // One of Sidebar's own helpers (HWiNFO, RTSS, Lossless Scaling, an engine) starting up took the
                    // focus: that is not the user leaving the panel.
                    Log.Info($"[panel] focus taken by {helper} (Sidebar's own): panel stays");
                    TakeFocus();
                    return;
                }
                Log.Info($"[panel] closed: the focus went to {ForegroundName()}");
                Close(returnFocus: false);
            });
        };
        Closing += (_, e) => { if (!_closingForGood) { e.Cancel = true; Close(returnFocus: true); } };
    }

    // Opened by a start from the Start menu (or the autostart): Windows closes the Start menu only afterwards and
    // gives the focus back to the window that was in front before (e.g. the browser). That is not the user leaving
    // the panel: for two seconds the panel takes the focus back instead of closing.
    public TimeSpan StartGrace { get; set; }
    private DateTime _graceUntil;

    private bool InStartGrace()
    {
        if (DateTime.UtcNow >= _graceUntil) return false;
        Log.Info($"[panel] focus went to {ForegroundName()} right after the start: panel stays");
        _lastFront = Native.GetForegroundWindow();
        TakeFocus();
        return true;
    }

    private bool _excludedFromCapture;
    private bool _dialogOpen;

    /// <summary>Lets the user pick files; the panel is open, but out of sight while the dialog is shown. Null when cancelled.</summary>
    public string[]? PickFiles(string title, string filter) => WithDialog(new(false, title, filter, "", "", 0, 0, 0), () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, Multiselect = true, CheckFileExists = true };
        return dialog.ShowDialog(this) == true ? dialog.FileNames : null;
    });

    /// <summary>Asks where to save a file, with a name to begin with; null if cancelled.</summary>
    public string? PickSave(string title, string filter, string extension, string name)
    {
        // With its extension: Windows would take the end of "...-2.5x" for one and add none.
        name += "." + extension;
        return WithDialog(new(true, title, filter, extension, name, 0, 0, 0), () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Title = title, Filter = filter, DefaultExt = extension, AddExtension = true, OverwritePrompt = true, FileName = name };
            return dialog.ShowDialog(this) == true ? [dialog.FileName] : null;
        })?.FirstOrDefault();
    }

    /// <summary>
    /// A dialog of Windows is shown: the panel is still open (the game and Lossless Scaling wait), but out of sight, and the
    /// controller belongs to the dialog and the on-screen keyboard.
    /// </summary>
    public bool DialogOpen => _dialogOpen;
    public event Action? DialogChanged;
    private bool _closeAfterDialog;

    private string[]? WithDialog(FileDialogs.Wanted wanted, Func<string[]?> here)
    {
        if (_dialogOpen) return null;
        EndInput();
        _dialogOpen = true;
        _closeAfterDialog = false;
        try
        {
            DialogChanged?.Invoke();
            Native.GetWindowRect(_hwnd, out var r);
            _slideGeneration++;
            Native.SetWindowPos(_hwnd, IntPtr.Zero, Parked, Parked, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            var files = FileDialogs.Ask(wanted with { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2, Sidebar = Environment.ProcessId }, out var shown);
            return shown ? files : here();
        }
        finally
        {
            _dialogOpen = false;
            DialogChanged?.Invoke();
            if (_closeAfterDialog) Close(returnFocus: true);
            else if (_open)
            {
                Native.SetWindowPos(_hwnd, IntPtr.Zero, _xShown, _top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                TakeFocus();
                _web.Focus();
            }
        }
    }

    /// <summary>The panel would cover the right part of the on-screen keyboard: it ends above it.</summary>
    private void MakeRoomForKeyboard()
    {
        if (_dialogOpen || _slidingIn) return;
        var room = TouchKeyboard.Shown() is { } k && k.Left < _xShown + _width && k.Right > _xShown && k.Top > _top + 200 && k.Top < _top + _height ? k.Top - _top : _height;
        if (room == _room) return;
        _room = room;
        if (_input is not null) _input.Height = room;
        Native.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, _width, room, Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        Log.Info(room == _height ? "[panel] on-screen keyboard gone: full height again" : $"[panel] on-screen keyboard: the panel ends above it, {room} of {_height} pixels");
    }
    private int _room; // the panel's height at the moment

    /// <summary>The colour behind the page, seen for a moment before it is painted: the lower end of the look's background (style.css).</summary>
    public void SetLook(string look)
    {
        if (look == _look) return;
        _look = look;
        var (r, g, b) = look switch { "box" => ((byte)0x0c, (byte)0x0f, (byte)0x0c), "cube" => ((byte)0x12, (byte)0x0f, (byte)0x26), _ => ((byte)0x10, (byte)0x17, (byte)0x1f) };
        Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        _web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(r, g, b);
    }
    private string _look = "vapor";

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
        // Every start uses a folder of its own for the web UI's data: WebView2 processes of a Sidebar that just ended
        // can still hold the old folder, and a new start on it waited for ever (panel "opened" but nothing to see).
        // Folders of earlier starts are removed. If the web UI does not come up within 15 s, it is tried once more on
        // another fresh folder.
        DeleteOldWebViewFolders();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var folder = System.IO.Path.Combine(AppPaths.DataDir, "WebView2", $"run-{Environment.ProcessId}-{attempt}");
                var init = InitWebView(folder);
                if (await Task.WhenAny(init, Task.Delay(TimeSpan.FromSeconds(15))) == init)
                {
                    await init; // throws if it failed
                    Log.Info($"[panel] web UI started{(attempt > 1 ? $" (attempt {attempt})" : "")}");
                    break;
                }
                if (attempt >= 2) throw new TimeoutException("WebView2 did not start within 15 s, twice");
                Log.Info("[panel] web UI did not start within 15 s; trying again on a fresh folder");
            }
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
        }
        catch (Exception ex) { Log.Error("[panel] web UI could not be set up", ex); }
    }

    private async Task InitWebView(string folder)
    {
        var env = await CoreWebView2Environment.CreateAsync(null, folder);
        await _web.EnsureCoreWebView2Async(env);
        // The part of the web UI that draws the page can stop (driver reset, crash): the panel would stay empty.
        // It is loaded again instead.
        _web.CoreWebView2.ProcessFailed += (_, e) =>
        {
            Log.Info($"[panel] web UI process failed ({e.ProcessFailedKind}): loading the page again");
            try { _web.CoreWebView2.Reload(); } catch (Exception ex) { Log.Error("[panel] web UI could not be loaded again", ex); }
        };
    }

    /// <summary>The web UI folders of earlier starts (and the old shared one); a folder still in use is left alone.</summary>
    private static void DeleteOldWebViewFolders()
    {
        try
        {
            var root = System.IO.Path.Combine(AppPaths.DataDir, "WebView2");
            if (!System.IO.Directory.Exists(root)) return;
            foreach (var dir in System.IO.Directory.GetDirectories(root))
                try { System.IO.Directory.Delete(dir, true); } catch { }
            foreach (var file in System.IO.Directory.GetFiles(root))
                try { System.IO.File.Delete(file); } catch { }
        }
        catch { }
    }

    private static bool WebView2Installed()
    {
        try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch { return false; }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var msg = doc.RootElement.Clone();
            var type = msg.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "ready")
            {
                if (!_uiReady) Log.Info("[panel] web UI ready");
                _uiReady = true;
            }
            if (type == "painted") { _painted = true; BeginSlideIn(); return; }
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
    public void Open(IntPtr gameWindow) => Open(gameWindow, screenIsFree: false);

    /// <summary>The panel is out and lies over this window's program.</summary>
    public bool OpenedOver(IntPtr window) => _open && _openedOverGame && Native.PidOf(_returnFocusTo) == Native.PidOf(window);

    private void Open(IntPtr gameWindow, bool screenIsFree, bool cleared = false)
    {
        if (_open || _minimizing) return;
        if (!_uiReady) Log.Info("[panel] opening, but the web UI is not ready yet");
        if (_waitsForFocus is var waits && waits != IntPtr.Zero) { _waitsForFocus = IntPtr.Zero; GiveFocus(waits); } // opened anew before it was back
        _returnFocusTo = Native.GetForegroundWindow();
        _taskView = Native.IsTaskView(_returnFocusTo, RealPad.InXboxMode) ? _returnFocusTo : IntPtr.Zero;
        _openedOverGame = gameWindow != IntPtr.Zero && Native.PidOf(gameWindow) is var gamePid && gamePid != 0 && gamePid == Native.PidOf(_returnFocusTo);
        if (!_openedOverGame && Native.IsWindow(gameWindow) && !Native.IsIconic(gameWindow) && HelperInFront() is not null)
        {
            // One of Sidebar's own helpers was in front of the game at that moment: the focus belongs to the game.
            _returnFocusTo = gameWindow;
            _openedOverGame = true;
        }
        var anchor = gameWindow != IntPtr.Zero ? gameWindow : _returnFocusTo;

        if (!screenIsFree && !cleared && _openedOverGame && Scaling?.Invoke() == true && FullScreen.SeemsExclusive()) { ClearThenOpen(anchor); return; }

        var monitor = Native.MonitorOf(anchor);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        Native.GetMonitorInfo(monitor, ref info);
        Native.GetDpiForMonitor(monitor, 0, out var dpi, out _);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;

        // Full monitor height: over a fullscreen game the taskbar is not visible anyway.
        var r = info.rcMonitor;
        _top = r.Top;
        _room = _height = r.Bottom - r.Top;
        var density = Native.GetDpiForMonitor(monitor, 2 /* MDT_RAW_DPI */, out var rawX, out var rawY) == 0 ? Math.Sqrt((double)rawX * rawY) : 0;
        var size = PanelScale.For(r.Right - r.Left, _height, scale, density);
        _width = (int)Math.Round(PanelScale.DesignWidth * size);
        Log.Info($"[panel] size {size * 100:0} % on {r.Right - r.Left}x{_height} (Windows {scale * 100:0} %, {density:0} pixels per inch)");
        // WebView2 already applies the monitor's DPI scale; the zoom adds the rest.
        var zoom = Math.Clamp(size / scale, 0.5, 3.0);
        if (Math.Abs(_web.ZoomFactor - zoom) > 0.001) _web.ZoomFactor = zoom;
        _xShown = r.Right - _width;
        _xHidden = r.Right;

        var quiet = !screenIsFree && WithoutFocus(anchor, r);
        LetThrough(quiet && FullScreen.SeemsExclusive()); // before it comes onto the screen
        if (!screenIsFree)
        {
            // Opened again before the game was back: it still comes back when the panel closes.
            _minimizedGame = _restoring && Native.IsWindow(_restoredGame) && Native.IsIconic(_restoredGame) ? _restoredGame : IntPtr.Zero;
            if (_openedOverGame && _ownsScreen) { MinimizeThenOpen(anchor); return; }
        }
        if (_minimizedGame != IntPtr.Zero) (_returnFocusTo, _openedOverGame) = (_minimizedGame, true);
        _open = true;
        _painted = false;
        _graceUntil = StartGrace > TimeSpan.Zero ? DateTime.UtcNow + StartGrace : default;
        StartGrace = TimeSpan.Zero;
        _slidingIn = true;
        GetCursorPos(out _mouseRests);
        OpenChanged?.Invoke(true);
        Show();
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _xHidden, _top, _width, _height, Native.SWP_SHOWWINDOW | Native.SWP_NOACTIVATE);
        if (quiet)
        {
            SetNoActivate(true);
            _input = new PanelInput(_web, anchor, _xShown, _top, _width, _height, r.Left, scale * zoom, _excludedFromCapture, key => ShortcutKey?.Invoke(key) == true,
                () => { if (_open && _input is not null) GameWentAway(); },
                () => { if (_open) { Log.Info("[panel] closed: a click beside it"); Close(returnFocus: false); } }) { MouseUsed = () => Send(new { type = "mouse" }) };
            Log.Info("[panel] opened without taking the focus: the game stays as it is");
        }
        else if (_taskView != IntPtr.Zero && ReturnsToTaskView)
        {
            // The view closes as soon as it loses the focus. So it keeps it, and the keys it is steered with go to the panel.
            SetNoActivate(true);
            _overView = true;
            PadKeys.ForPanel = true;
            KeepPageAwake(true); // the page goes on as if it had the focus
            Log.Info("[panel] opened over the task view, which stays");
        }
        else
        {
            _overView = PadKeys.ForPanel = false;
            SetNoActivate(false);
            TakeFocus();
            _web.Focus();
        }
        Send(new { type = "shown" });
        _openedAt = DateTime.UtcNow;
        StartOutsideWatch();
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
        { "HWiNFO64", "HWiNFO32", "RTSS", "EncoderServer", "EncoderServer64", "RTSSHooksLoader", "RTSSHooksLoader64", "LosslessScaling", "LTMangoHudWindows", "LiveMeter", "WinGlass" };

    /// <summary>The process of the window in front if it is one Sidebar runs itself (or nothing is in front).</summary>
    private static string? HelperInFront() => HelperOf(Native.GetForegroundWindow());

    private static string? HelperOf(IntPtr front)
    {
        if (front == IntPtr.Zero) return "no window";
        Native.GetWindowThreadProcessId(front, out var pid);
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            if (p.Id == Environment.ProcessId) return null;
            if (Helpers.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase)) return p.ProcessName;
            var path = Native.GetProcessPath(pid); // not MainModule: that reads the memory of the process, and it can be a game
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

    // Windows does not always give the panel the focus when it opens (another program, e.g. RTSS starting, is in
    // front). Then it never loses the focus either, and a click on the desktop or another window did not close it.
    // While the panel is open, a new window in front that is not the panel or one of Sidebar's helpers closes it,
    // as a click elsewhere does when the panel has the focus.
    private System.Windows.Threading.DispatcherTimer? _outsideWatch;
    private IntPtr _lastFront;

    // The page gets mouse events too when it only slides under a resting pointer. It is told once the mouse was really moved.
    private MousePoint _mouseRests;
    private System.Windows.Threading.DispatcherTimer? _mouseWatch;

    private void WatchMouse()
    {
        if (_input is not null) return; // over a game, PanelInput sees every movement itself
        if (_mouseWatch is null)
        {
            _mouseWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _mouseWatch.Tick += (_, _) =>
            {
                if (_open && (!GetCursorPos(out var now) || (now.X == _mouseRests.X && now.Y == _mouseRests.Y))) return;
                _mouseWatch.Stop();
                if (_open) Send(new { type = "mouse" });
            };
        }
        _mouseWatch.Start();
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct MousePoint { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetCursorPos(out MousePoint point);

    private void StartOutsideWatch()
    {
        _lastFront = Native.GetForegroundWindow();
        if (_outsideWatch is null)
        {
            _outsideWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _outsideWatch.Tick += (_, _) => CheckOutside();
        }
        _outsideWatch.Start();
    }

    /// <summary>
    /// A picture Sidebar's own engines lay over the screen (WinGlass, Lossless Scaling) that has come in front of the
    /// open panel: the panel goes back above it. Without this it is open but not to be seen, and the shortcut seems to do
    /// nothing, as it closes it. Whatever made the engine do so: a start, a restart, a changed setting.
    /// </summary>
    public bool RaiseIfCovered()
    {
        if (!_open || _hwnd == IntPtr.Zero || !Native.GetWindowRect(_hwnd, out var own)) return false;
        var above = _hwnd;
        for (var i = 0; i < 300 && (above = GetWindow(above, 3 /* GW_HWNDPREV */)) != IntPtr.Zero; i++)
        {
            if (!IsWindowVisible(above) || Native.IsIconic(above) || !Native.GetWindowRect(above, out var r)) continue;
            var (x, y) = ((own.Left + own.Right) / 2, (own.Top + own.Bottom) / 2);
            if (x < r.Left || x >= r.Right || y < r.Top || y >= r.Bottom) continue;
            Native.GetWindowThreadProcessId(above, out var pid);
            string name;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); name = p.ProcessName; }
            catch { continue; }
            if (!name.Equals("WinGlass", StringComparison.OrdinalIgnoreCase) && !name.Equals("LosslessScaling", StringComparison.OrdinalIgnoreCase)) continue;
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            Log.Once("panel-covered-" + name, $"[panel] {name} had come in front of the panel: put back above it");
            return true;
        }
        return false;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    private void CheckOutside()
    {
        if (!_open) { _outsideWatch?.Stop(); return; }
        if (_dialogOpen) return;
        RaiseIfCovered();
        MakeRoomForKeyboard();
        if (_input is not null && Native.IsIconic(_returnFocusTo)) { GameWentAway(); return; }
        var front = Native.GetForegroundWindow();
        if (front == _lastFront) return;
        if (_input?.Settling == true) return; // Lossless Scaling had taken the front, the game is getting it back
        _lastFront = front;
        // Over a game that keeps the focus, the game in front is how it has to be.
        if (_input is not null && front != IntPtr.Zero && Native.PidOf(front) == Native.PidOf(_returnFocusTo)) return;
        if (_overView && Native.IsTaskView(front, RealPad.InXboxMode)) return;
        if (front == _hwnd || IsActive || _slidingIn || _dialogOpen || front == IntPtr.Zero) return;
        if (HelperInFront() is not null) return;
        if (InStartGrace() || GameWentDownNow()) return;
        Log.Info($"[panel] closed: {ForegroundName()} came to the front");
        Close(returnFocus: false);
    }

    public void Close(bool returnFocus)
    {
        if (!_open) return;
        if (_dialogOpen) { _closeAfterDialog = true; return; } // it is out of sight already, the dialog stays
        _open = false;
        _slidingIn = false;
        _pendingSlide = false;
        _paintTimeout?.Stop();
        OpenChanged?.Invoke(false);
        Send(new { type = "hidden" });
        if (_overView) { LeaveTaskView(returnFocus); return; }
        var kept = _input is not null; // the game had the focus all the time
        var leaves = _input?.UserLeaves == true;
        EndInput();
        SetNoActivate(true);
        StartSlide();
        // The game is brought back whenever it is down, whoever minimized it. Only if the user has gone to another program
        // (Alt + Tab, a click there), it stays down.
        var down = _minimizedGame != IntPtr.Zero ? _minimizedGame : _openedOverGame && Native.IsIconic(_returnFocusTo) ? _returnFocusTo : IntPtr.Zero;
        _minimizedGame = IntPtr.Zero;
        if (down != IntPtr.Zero)
        {
            if (!leaves) RestoreMinimized(down, unlessElsewhere: !returnFocus);
            return;
        }
        if (kept) { if (!leaves) SeeThatGameIsUp(_returnFocusTo); return; }
        if (!returnFocus)
        {
            // Closed by a click into the game: a helper that is still starting (HWiNFO needs some seconds) must not take
            // the focus from it either.
            var game = GameWindow?.Invoke() ?? IntPtr.Zero;
            if (game != IntPtr.Zero && Native.InFront(Native.PidOf(game))) KeepFocusOnGame(Native.GetForegroundWindow(), false);
            return;
        }
        var back = _returnFocusTo;
        if (_openedOverGame && !Native.IsWindow(back)) back = GameWindow?.Invoke() ?? IntPtr.Zero;
        if (back == IntPtr.Zero || !Native.IsWindow(back) || Native.IsShellSurface(back)) return; // Windows picks the next window
        if (_openedOverGame && RealPad.InXboxMode && PadUsers.GoesByFront(back)) { GiveBackOnceLetGo(back); return; }
        if (_openedOverGame) RestoreGame(back);
        GiveFocus(back);
        KeepFocusOnGame(back, _openedOverGame);
    }

    private IntPtr _waitsForFocus; // gets it as soon as the button that closed the panel is let go

    /// <summary>In front again, such a program would take the button that closed the panel for a press of its own.</summary>
    private async void GiveBackOnceLetGo(IntPtr game)
    {
        _waitsForFocus = game;
        for (var i = 0; i < 100 && _waitsForFocus == game && !_open && RealPad.ButtonHeld; i++) await Task.Delay(20);
        if (_waitsForFocus != game) return; // the panel was opened again meanwhile
        _waitsForFocus = IntPtr.Zero;
        var front = Native.GetForegroundWindow();
        if (_open || !Native.IsWindow(game) || front != IntPtr.Zero && front != _hwnd && front != game && HelperInFront() is null) return; // the user went elsewhere
        RestoreGame(game);
        GiveFocus(game);
        KeepFocusOnGame(game, true);
    }

    private IntPtr _taskView; // the panel was opened from it
    private bool _overView;   // and lies over it without the focus

    private async void LeaveTaskView(bool returnFocus)
    {
        _overView = false;
        StartSlide();
        KeepPageAwake(false);
        // The button that closed the panel must not reach the view: B would leave it.
        for (var i = 0; i < 100 && !_open && RealPad.ButtonHeld; i++) await Task.Delay(20);
        await Task.Delay(60);
        if (_open) return;
        PadKeys.ForPanel = false;
        if (returnFocus && !Native.IsTaskView(Native.GetForegroundWindow(), RealPad.InXboxMode)) ReturnToTaskView();
    }

    /// <summary>For tests.</summary>
    internal static bool ReturnsToTaskView { get; set; } = true;

    /// <summary>
    /// Opened from the task view, the panel goes back to it. Windows closes the view when another window takes the focus, but
    /// not always: only if none is to be seen it is opened, as the same keys close one that is there. The button that closed
    /// the panel must be let go before, or the view gets it and goes on into the chosen program.
    /// </summary>
    private async void ReturnToTaskView()
    {
        bool There() => Native.IsTaskView(Native.GetForegroundWindow(), RealPad.InXboxMode);
        for (var i = 0; i < 100 && !_open && RealPad.ButtonHeld; i++) await Task.Delay(20);
        await Task.Delay(40); // Windows is told of it, too
        for (var attempt = 1; attempt <= 2 && !_open; attempt++)
        {
            var view = TaskViewShown();
            if (view != IntPtr.Zero) GiveFocus(view);
            else foreach (var (key, up) in new (byte, bool)[] { (0x5B, false), (0x09, false), (0x09, true), (0x5B, true) }) keybd_event(key, 0, up ? 2u : 0, 0);
            for (var i = 0; i < 30 && !There(); i++) await Task.Delay(50);
            await Task.Delay(250);
            if (!There()) continue;
            Log.Info($"[panel] back in the task view ({(view != IntPtr.Zero ? "it was still there" : "Windows had closed it, opened again")}{(attempt > 1 ? ", second try" : "")})");
            return;
        }
        if (!_open) Log.Info($"[panel] the task view did not come back, in front: {ForegroundName()}");
    }

    private static IntPtr TaskViewShown()
    {
        var found = IntPtr.Zero;
        for (var h = IntPtr.Zero; found == IntPtr.Zero && (h = FindWindowExW(IntPtr.Zero, h, null, null)) != IntPtr.Zero;)
            if (Native.ClassOf(h) is "ShellUXFrameWindowClass" or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" && IsWindowVisible(h)
                && DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked == 0
                && Native.GetWindowRect(h, out var r) && r.Right - r.Left > 300 && r.Bottom - r.Top > 200) found = h;
        return found;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? name, string? title);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nint extra);

    /// <summary>
    /// A game in exclusive full screen minimizes itself when the panel takes the focus. Closed with the hotkey, B or the
    /// panel's button, the panel brings it back, so it need not be opened from the taskbar.
    /// </summary>
    private static bool RestoreGame(IntPtr game)
    {
        if (!Native.IsIconic(game)) return false;
        Native.ShowWindowAsync(game, 9 /* SW_RESTORE */); // not waited for: a busy game must not hold up the panel
        Log.Info("[panel] the game had minimized itself (exclusive full screen); brought back");
        return true;
    }

    /// <summary>
    /// After closing, the game gets the focus back, so it reacts to the keyboard at once (no click into it needed).
    /// The panel sliding out, or a helper starting right then (Lossless Scaling starts again when the panel closes), can
    /// take the focus a moment later: for two seconds the focus goes back to the game whenever Sidebar or one of its
    /// helpers has it, and for fifteen if it is HWiNFO or no window at all (HWiNFO starts slowly, and its window is
    /// hidden at once). A window the user chooses (another program) is left alone.
    /// </summary>
    private int _keepGeneration;
    private void KeepFocusOnGame(IntPtr game, bool restore)
    {
        var restored = false;
        var until = DateTime.UtcNow.AddSeconds(2);
        var generation = ++_keepGeneration;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        var logged = false;
        var nobody = 0; // looks in a row at which no window was in front
        timer.Tick += (_, _) =>
        {
            if (_open || generation != _keepGeneration || DateTime.UtcNow > until.AddSeconds(13) || !Native.IsWindow(game)) { timer.Stop(); return; }
            // Closed again so quickly that the game only minimizes now: brought back once more, then it is left alone.
            if (restore && !restored && until - DateTime.UtcNow > TimeSpan.FromSeconds(1.2) && RestoreGame(game))
            {
                restored = true;
                Native.SetForegroundWindow(game);
                return;
            }
            var front = Native.GetForegroundWindow();
            // For a moment that is so whenever the front changes, also while the task view opens: given back then, it closed again.
            nobody = front == IntPtr.Zero ? nobody + 1 : 0;
            if (front == game || nobody is 1 or 2 || Native.ClassOf(front) == "ForegroundStaging") return;
            Native.GetWindowThreadProcessId(front, out var frontPid);
            var ours = front == IntPtr.Zero || frontPid == (uint)Environment.ProcessId || HelperInFront() is not null;
            if (!ours) { timer.Stop(); return; }
            if (DateTime.UtcNow > until && front != IntPtr.Zero && HelperInFront()?.StartsWith("HWiNFO", StringComparison.OrdinalIgnoreCase) != true) return;
            // Minimized by one of ours taking the focus just now: only the focus would leave it down there.
            if (Native.IsIconic(game)) { if (!restore) { timer.Stop(); return; } RestoreGame(game); }
            var had = ForegroundName();
            GiveFocus(game);
            if (!logged) { logged = true; Log.Info($"[panel] focus given back to the game (it was at {had})"); }
        };
        timer.Start();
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
                if (_open) { WatchMouse(); SlideInFinished?.Invoke(); LogShown(); }
                // Closed: wait off every screen, still drawn, so the next open starts at once.
                if (!_open) { Native.SetWindowPos(_hwnd, IntPtr.Zero, Parked, Parked, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE); LetThrough(false); LetGo(); }
            });
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Panel slide" };
        thread.Start();
    }

    private bool _painted;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    /// <summary>Where the opened panel really is (for "the panel opened but nothing is to be seen").</summary>
    private void LogShown()
    {
        try
        {
            Native.GetWindowRect(_hwnd, out var r);
            DwmGetWindowAttribute(_hwnd, 14 /* DWMWA_CLOAKED */, out var cloaked, 4);
            Log.Info($"[panel] shown at {r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top} (wanted {_xShown},{_top} {_width}x{_height}), " +
                     $"visible {IsWindowVisible(_hwnd)}, cloaked {cloaked}, page painted {_painted}, web UI ready {_uiReady}, in front: {ForegroundName()}");
        }
        catch { }
    }

    private static string ForegroundName()
    {
        var front = Native.GetForegroundWindow();
        if (front == IntPtr.Zero) return "no window";
        Native.GetWindowThreadProcessId(front, out var pid);
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); return p.Id == Environment.ProcessId ? "the panel" : p.ProcessName; }
        catch { return "?"; }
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
