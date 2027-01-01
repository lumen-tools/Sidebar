using System.Text.Json;
using System.Threading;
using System.Windows;

namespace Sidebar;

/// <summary>
/// Runs in the background with no window of its own. Opens the panel on Insert or View + Y,
/// keeps track of the game in the foreground and applies its profile to the engines.
/// </summary>
public sealed class App : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Sidebar's own frame generation process (started by FrameGenEngine): no app, no panel.
        if (args.Length > 0 && args[0] == "--framegen") return FrameGen.FrameGenHost.Run(args);

        // Beside the running Sidebar: shows the controllers again when it has ended.
        if (args.Length > 0 && args[0] == "--watch") return ControllerBridge.Watch(args);

        // SidebarStart.exe: a file dialog for Sidebar, below the on-screen keyboard.
        if (args.Length > 1 && args[0] == FileDialogs.Argument) return FileDialogs.Run(args);

        // SidebarStart.exe (Sidebar without uiAccess, for the scheduled task, the setup and the Start menu) starts
        // Sidebar.exe through the shell, so Windows grants it uiAccess (the panel above full screen games).
        if (UiAccess.IsStarter && !args.Any(a => a is "--uninstall" or "--quit" or "--release-controllers") && Launcher.IsElevated() && UiAccess.StartMain(args)) return 0;

        // Started as the user (Start menu, Windows search): open the running Sidebar or start it elevated.
        if (!Launcher.IsElevated() && !args.Any(a => a is "--uninstall" or "--quit" or "--release-controllers")) return Launcher.Run(args);

        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        return app.Run();
    }

    /// <summary>"2.3.5 (Build 482)"; without the number if it was not built by the CI.</summary>
    private static readonly string VersionText = typeof(App).Assembly.GetName().Version?.ToString(3)
        + (typeof(App).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "Build")?.Value is { Length: > 0 } build ? $" (Build {build})" : "");

    internal const string MutexName = @"Local\Sidebar.SingleInstance";
    private const string OpenEventName = Launcher.OpenEventName;
    private const string QuitEventName = Launcher.QuitEventName;
    private EventWaitHandle? _quitSignal;
    private RegisteredWaitHandle? _quitWait;

    private Mutex? _single;
    private EventWaitHandle? _openSignal;
    private RegisteredWaitHandle? _openWait;
    private PanelWindow? _panel;
    private HotkeyService? _hotkey;
    private PanelShortcut? _shortcut;
    private string _padNote = "";      // the same for the controller's shortcut
    private string _shortcutNote = ""; // "asking" while a new one is asked for, "no" if the keys pressed cannot be one
    private ControllerService? _controller;
    private ControllerBridge? _bridge;
    private SteamInput? _steamInput;
    private GamepadCursor? _cursor;
    private PadFocus? _padFocus;
    private GameBarWatch? _gameBar;
    private GameTracker? _games;
    private ScalingQuestion? _scaling;
    private readonly ProfileStore _profiles = new();
    private readonly EngineHost _engines = new();
    private readonly Audio.LoopbackMeter _loopback = new();
    private readonly Lazy<List<GpuList.Gpu>> _gpus = new(GpuList.Get);
    private int _meterTicks;
    private string? _lastOutputProblem = "?";
    private string? _lastChainProblem = "?";
    private bool _deviceChecking;
    private readonly System.Windows.Threading.DispatcherTimer _importTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly System.Windows.Threading.DispatcherTimer _meterTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _autostartOn;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var args = e.Args.Select(a => a.ToLowerInvariant()).ToHashSet();
        if (args.Contains("--uninstall")) { Uninstaller.Run(QuitEventName); Shutdown(); return; }
        if (args.Contains("--release-controllers")) { ReleaseControllers(); Shutdown(); return; }
        if (args.Contains("--quit"))
        {
            if (args.Contains("--update")) ControllerBridge.StayHiddenForUpdate();
            Launcher.Signal(QuitEventName);
            Shutdown();
            return;
        }
        if (args.Contains("--install")) Autostart.Set(true);

        // A second start just opens the panel of the running instance.
        _single = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Only a start by the user opens the panel; the autostart task finding Sidebar already running does not.
            if (!args.Contains("--autostart")) Launcher.Signal(OpenEventName);
            Shutdown();
            return;
        }
        _openSignal = Launcher.CreateSharedEvent(OpenEventName, autoReset: true);
        _openWait = ThreadPool.RegisterWaitForSingleObject(_openSignal, (_, _) => Dispatcher.Invoke(() => OpenPanel("second start (Start menu, autostart)")), null, -1, false);
        _quitSignal = Launcher.CreateSharedEvent(QuitEventName, autoReset: true);
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quitSignal, (_, _) => Dispatcher.Invoke(Quit), null, -1, true);

        DispatcherUnhandledException += (_, args) => { Log.Error("Unhandled error", args.Exception); args.Handled = true; };
        CrashLog.Start();
        Log.Info($"Sidebar {VersionText} started{(UiAccess.Active() ? " (uiAccess: above full screen games)" : UiAccess.IsStarter ? " (without uiAccess)" : "")}");

        // First of all, before the panel and the engines load (12 s on a handheld that is just starting): a program that
        // opens the controller before it is hidden (Steam) keeps it, and then follows it behind the panel.
        _bridge = new ControllerBridge { Game = () => _games?.Current is { } g ? Native.PidOf(g.Window) : 0 };
        ControllerBridge.StartWatcher(); // also without the controller drivers: it tells the user if Sidebar crashes
        _steamInput = new SteamInput { SeesController = _bridge.VisibleToProgramFrom };
        _cursor = new GamepadCursor();
        // Only for a game that has the real controller (it was there before Sidebar); others have the virtual one.
        _cursorTimer.Tick += (_, _) => CheckCursor();
        _padFocus = new PadFocus { Game = () => !PanelInUse && _cursor?.On == true ? CursorProgram() : _games?.Current is { } g && Native.PidOf(g.Window) is var pid and not 0 && _bridge.HoldsReal(pid) ? pid : 0 };
        _autostartOn = Autostart.IsEnabled();
        RtssEngine.RecoverAtStart(System.IO.Path.Combine(AppPaths.DataDir, "rtss"));
        FrameGen.CursorControl.RecoverAtStart(); // pointer speed / pointers after an engine that did not end cleanly
        // Windows shuts down or signs out: stop the engines cleanly (RTSS entries, audio device).
        SessionEnding += (_, _) => { Log.Info("Windows session ends"); ControllerBridge.SessionEnds = true; Quit(); };
        _engines.StatusChanged += () => Dispatcher.BeginInvoke(PushState);
        // The device list changed (a device came or went): the profile's output is checked and applied again.
        _engines.DevicesChanged += () => Dispatcher.BeginInvoke(() => { if (ConnectedOutput()) ApplyCurrent(); });
        _engines.WindowsOutputChanged += (id, cable, name) =>
        {
            ShowSwitching(); // at once, before anything else
            Dispatcher.BeginInvoke(() => WindowsOutputChanged(id, cable, name));
        };
        // "Switching ..." for every change of the output, as soon as it starts; the result is checked when it is done.
        _engines.SoundSwitching += on =>
        {
            if (on) ShowSwitching();
            else ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); Dispatcher.BeginInvoke(() => CheckDevices()); });
        };

        _games = new GameTracker();
        _games.Changed += game =>
        {
            Log.Info($"Game: {game?.Exe ?? "none"}");
            _scaling?.GameChanged(game?.Exe);
            if (game is null) _cursorRefusedOver = _cursorWantedOver = _cursorNote = ""; // asked anew the next time
            ApplyCurrent();
            PushState();
        };

        _scaling = new ScalingQuestion(_profiles.ScalingIsOff, _profiles.SetScalingOff, () => { ApplyCurrent(); PushState(); });
        _engines.ScalingIsOff = _scaling.IsOff;
        _engines.CouldNotScale += exe => Dispatcher.BeginInvoke(() => _scaling.Failed(exe));
        _engines.Scaled += exe => Dispatcher.BeginInvoke(() => _scaling.Scaled(exe));

        _panel = new PanelWindow();
        // Shader over the whole screen: the panel stays out of it (see ShaderEngine).
        ShaderEngine.DesktopShadingChanged += on => Dispatcher.BeginInvoke(() => _panel?.SetCaptureExcluded(on));
        _panel.MessageReceived += OnUiMessage;
        _engines.ScalingCountdown += number => Dispatcher.BeginInvoke(() =>
        {
            // Auto: over the game only, never over the desktop. Manual: over whatever is in front.
            var manual = _engines.ManualScaling;
            var game = manual ? Native.GetForegroundWindow() : _games?.Current?.Window ?? IntPtr.Zero;
            if (_panel?.IsOpen == true || (!manual && !Native.InFront(Native.PidOf(game)))) number = null;
            if (number is null && _countdown is null) return;
            (_countdown ??= new CountdownWindow()).ShowNumber(number, game);
        });
        _panel.GameWindow = () => _games?.Current?.Window ?? IntPtr.Zero;
        _panel.ShortcutKey = key => _shortcut?.Keys.Contains(key) == true;
        await _panel.InitializeAsync();

        _hotkey = new HotkeyService();
        _shortcut = new PanelShortcut(_profiles.PanelKeys);
        _shortcut.Pressed += () => Dispatcher.BeginInvoke(() => TogglePanel("the keyboard"));
        _shortcut.Captured += keys => Dispatcher.BeginInvoke(() =>
        {
            if (_shortcutNote != "asking") return;
            _shortcutNote = keys is { Length: 0 } ? "no" : "";
            if (keys is { Length: > 0 })
            {
                _profiles.PanelKeys = keys;
                _shortcut.Keys = _profiles.PanelKeys;
                Log.Info($"[shortcut] the panel opens with {HotkeyService.Describe(_shortcut.Keys)}");
            }
            PushState();
        });
        _hotkey.ResetPressed += () => _engines.ResetOnePercentLow(fromPanel: false);

        ControllerService.Shortcut = _profiles.PadButtons;
        _controller = new ControllerService();
        _controller.Captured += buttons => Dispatcher.BeginInvoke(() =>
        {
            if (_padNote != "asking") return;
            _padNote = buttons == PadCapture.Refused ? "no" : "";
            if (buttons > 0) SetPadButtons(buttons);
            PushState();
        });
        _panel.OpenChanged += open =>
        {
            _controller.PanelOpen = open;
            if (!open) { _shortcut?.Capture(false); _controller.Capture(false); _shortcutNote = _padNote = ""; }
            if (!open) { _resetPctTaken = false; ApplyResetShortcut(); } // closed while it asked for a new shortcut
            _games.PanelOpen = open;
            _bridge.PanelOpen = open;
            if (_cursor is not null) _cursor.PanelOpen = open;
            Linger(open);
            UpdateCursor();
            if (open) ControllerBridge.LogRumble();
            _engines.PanelChanged(open);
            if (open) _scaling?.Interrupted();
            if (open) { CheckImports(); _importTimer.Start(); } else _importTimer.Stop();
            // Channel meter: only measured for the panel while it is open (20 times a second).
            // The meter starts once the panel is fully in, so starting audio capture never slows the slide.
            if (!open) { _meterTimer.Stop(); _loopback.Stop(); }
        };
        _panel.DialogChanged += () =>
        {
            var open = _panel.IsOpen && !_panel.DialogOpen;
            _controller.PanelOpen = open;
            _bridge.PanelOpen = open;
            if (_cursor is not null) _cursor.PanelOpen = open;
            UpdateCursor();
        };
        _panel.PadReachesGame = game => _bridge?.Reaches(Native.PidOf(game)) == true;
        if (_cursor is not null) _cursor.InGame = () => _games?.Current is { } g && Native.InFront(Native.PidOf(g.Window));
        _panel.Scaling = () => _engines.FrameGenActive;
        _panel.CloseScaling = () => _engines.CloseScalingForPanel();
        _panel.SlideInFinished += () =>
        {
            if (_meterTimer.IsEnabled) return;
            _lastOutputProblem = "?"; _lastChainProblem = "?"; _meterTicks = 0; _meterTimer.Start();
        };
        _importTimer.Tick += (_, _) => CheckImports();
        CheckImports();
        _meterTimer.Tick += (_, _) =>
        {
            // Surround on: the cable's channels as they arrive. Off: what Windows plays to its output (as Live Meter).
            var meter = _engines.Meter();
            string source;
            if (meter is not null) { _loopback.Stop(); source = "surround"; }
            else
            {
                if (!_loopback.Running) _loopback.Start();
                meter = _loopback.Take();
                source = "Windows output: " + _loopback.Device;
            }
            _panel?.Send(new { type = "meter", names = meter?.Names, levels = meter?.Levels, source });

            // Once a second while the panel is open (as in Virtual Surround Host).
            if (++_meterTicks % 20 == 1) CheckDevices();
        };
        SetXboxTwice(_profiles.XboxTwice);
        _gameBar = new GameBarWatch();
        _gameBar.Changed += open => _engines.GameBarChanged(open);
        _gameBar.Twice += () => Dispatcher.BeginInvoke(() => TogglePanel("the Xbox button, pressed twice"));
        _controller.ToggleRequested += () => Dispatcher.BeginInvoke(() => TogglePanel("the controller"));
        PadKeys.Pressed += key => { var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); Dispatcher.BeginInvoke(() => { if (_panel?.IsOpen == true) _panel.Send(new { type = "nav", key, at, ui = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }); }); };
        _controller.Navigate += key => { var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); Dispatcher.BeginInvoke(() => { var ui = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); _panel?.HidePointer(); _panel?.Send(new { type = "nav", key, at, ui }); }); };

        _engines.SetOverlayHidden(_profiles.OverlayHidden);
        ApplyCurrent();

        // First start (or right after installing): show the setup page.
        if (!SetupDone || args.Contains("--install"))
        {
            // The setup page comes only once it can list the programs (otherwise "Done" could be pressed before),
            // and stays until "Done", even when the setup window or another one takes the focus.
            _showSetup = true;
            // The panel closes as always (hotkey, B, a click elsewhere); the setup page comes again at the next open
            // until "Done".
            _afterComponents = () => OpenPanel("after the setup page");
            PushComponents();
            var fallback = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            fallback.Tick += (_, _) => { fallback.Stop(); var open = _afterComponents; _afterComponents = null; open?.Invoke(); };
            fallback.Start();
        }
        else if (args.Contains("--open")) _openWhenReady ??= "--open"; // started from the Start menu
        _startupDone = true;
        OpenIfWaiting();
    }

    // ---------- the controller as a mouse ----------

    private void SetCursor(bool on)
    {
        if (_cursor is null || _cursor.On == on) return;
        _cursor.On = on;
        UpdateCursor();
    }

    // The panel has closed: read on until the button that closed it is let go, so that the game does not get it (PadFocus).
    private System.Windows.Threading.DispatcherTimer? _lingerTimer;
    private bool _lingers;
    private long _closedAt;
    private void Linger(bool open)
    {
        _lingers = !open;
        _closedAt = Environment.TickCount64;
        if (_lingerTimer is null)
        {
            _lingerTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
            _lingerTimer.Tick += (_, _) =>
            {
                if (_lingers && Environment.TickCount64 - _closedAt < 2500 && RealPad.InXboxMode && RealPad.ButtonHeld) return;
                _lingerTimer.Stop();
                if (!_lingers) return;
                _lingers = false;
                UpdateCursor();
            };
        }
        if (open) _lingerTimer.Stop(); else _lingerTimer.Start();
    }

    /// <summary>The panel is there to be used: open, and no dialog of Windows in its place.</summary>
    private bool PanelInUse => _panel is { IsOpen: true, DialogOpen: false };
    private bool ReadsPage => (PanelInUse || _lingers) && RealPad.InXboxMode;

    /// <summary>While the controller is the mouse (or moves in the panel), nobody else gets it.</summary>
    private void UpdateCursor()
    {
        var mouse = _cursor?.On == true;
        if (_bridge is not null) _bridge.CursorOn = mouse;
        if (_padFocus is not null) { _padFocus.KeysPass = mouse && !PanelInUse; _padFocus.Wanted = mouse || PanelInUse; }
        var read = ReadsPage;
        _panel?.KeepPageAwake(read && !PanelInUse);
        _panel?.Send(new { type = "pad", on = read });
        if (!read) PadSources.Set(PadSources.Page, default); // nothing stays pressed
        _steamInput?.PanelChanged(mouse || _panel?.IsOpen == true);
        if (mouse) _cursorTimer.Start(); else _cursorTimer.Stop();
    }

    // Desktop Mode is for the desktop and launchers: in a game it goes off by itself, on the desktop as in Xbox mode.
    private readonly System.Windows.Threading.DispatcherTimer _cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string _cursorNote = "";
    // A launcher can draw its window like a game and be taken for one: the known ones never count here, and any other keeps
    // Desktop Mode if it is switched on a second time over it.
    private string _cursorRefusedOver = "", _cursorWantedOver = "";
    private bool CursorEndsIn(GameInfo game) => !GameTracker.OnDesktopList(game.Exe) && !game.Exe.Equals(_cursorWantedOver, StringComparison.OrdinalIgnoreCase);
    private bool GameInFront => _games?.Current is { } g && Native.PidOf(g.Window) is var pid and not 0 && Native.InFront(pid) && CursorEndsIn(g);
    /// <summary>Desktop Mode: the program in front, unless it is a game (it goes off there), Sidebar or a part of Windows.</summary>
    private uint CursorProgram()
    {
        var front = Native.GetForegroundWindow();
        if (front == IntPtr.Zero || GameInFront || Native.IsWindowsOwn(front)) return 0;
        var pid = Native.PidOf(front);
        return pid == (uint)Environment.ProcessId ? 0 : pid;
    }

    private void CheckCursor()
    {
        if (_cursor?.On != true || _panel?.IsOpen == true || !GameInFront) return;
        Log.Info($"[cursor] off: {_games?.Current?.Exe} is in front");
        SetCursor(false);
        _cursorRefusedOver = _games?.Current?.Exe ?? "";
        _cursorNote = "Switched off: not in games \u00b7 a launcher? Switch it on once more";
        PushState();
    }

    private CountdownWindow? _countdown;
    private bool _startupDone;
    private DateTime _pageReadyAt;
    private System.Windows.Threading.DispatcherTimer? _settleTimer;

    /// <summary>The panel opens only once Sidebar is set up and its page has loaded ("ready").</summary>
    private void OpenIfWaiting()
    {
        _panelReady = _startupDone && _pageReady;
        if (_panelReady && _openWhenReady is { } waiting && _afterComponents is null) { _openWhenReady = null; OpenPanel(waiting); }
    }

    private bool _fixFailed; // the last "fix" did not help: the warning says so

    /// <summary>
    /// The current Windows output and any problem, and whether the chain's format is the same everywhere. Both talk to
    /// the audio devices, which can take a while, so they run in the background: the panel never waits for them.
    /// A warning stays until a check finds the problem gone; it cannot be clicked away.
    /// </summary>
    private void CheckDevices(bool afterFix = false)
    {
        if (_deviceChecking) return;
        _deviceChecking = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            (string Device, string? Problem, string? Fix, bool Switching) output = ("", null, null, false);
            string? chain = null;
            try { output = _engines.OutputStatus(); } catch { }
            try { chain = _engines.SurroundChainProblem(); } catch { }
            Dispatcher.BeginInvoke(() =>
            {
                _deviceChecking = false;
                if (afterFix) _fixFailed = output.Problem is not null;
                else if (output.Problem is null) _fixFailed = false;
                var problem = output.Problem is null ? null
                    : _fixFailed ? output.Problem + ". Sidebar could not change it: set the output in the Windows sound settings." : output.Problem;
                var key = output.Device + "|" + problem + "|" + output.Switching;
                if (key != _lastOutputProblem)
                {
                    _lastOutputProblem = key;
                    _panel?.Send(new { type = "outputCheck", device = output.Device, problem, fix = output.Fix, switching = output.Switching });
                    if (problem is not null) Log.Info($"[surround] output check: {problem}");
                }
                // Switching: look again shortly, so "Switching ..." turns into the result.
                if (output.Switching)
                    ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(1000); Dispatcher.BeginInvoke(() => CheckDevices()); });
                if (chain != _lastChainProblem)
                {
                    _lastChainProblem = chain;
                    _panel?.Send(new { type = "chainCheck", problem = chain });
                    if (chain is not null) Log.Info($"[surround] chain check: {chain}");
                }
            });
        });
    }

    private void CheckAfterFix()
    {
        if (_deviceChecking) { ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(300); Dispatcher.BeginInvoke(CheckAfterFix); }); return; }
        CheckDevices(afterFix: true);
    }

    private bool _showSetup;
    private static readonly string SetupFlag = System.IO.Path.Combine(AppPaths.DataDir, "setup-done");
    private static bool SetupDone => System.IO.File.Exists(SetupFlag);

    private DateTime _lastToggle;

    /// <summary>The Xbox button pressed twice opens and closes the panel (GameBarWatch).</summary>
    private void SetXboxTwice(bool on) => GameBarWatch.Enabled = on;

    private void TogglePanel(string why)
    {
        if (_panel is null) return;
        if (_panel.IgnoresPress()) return;
        // Presses that pile up while Sidebar is busy arrive together: they count as one, so the panel does not open and
        // close again at once (which looks like nothing happened).
        var now = DateTime.UtcNow;
        if (now - _lastToggle < TimeSpan.FromMilliseconds(300)) return;
        _lastToggle = now;
        if (!_panel.IsOpen) OpenPanel(why);
        else if (_panel.RaiseIfCovered()) Log.Info($"[panel] {why}: it was open behind an engine's picture, now in front");
        else ClosePanel();
    }

    private bool _panelReady;      // Sidebar is set up and the panel's page has loaded (an open request before that waits)
    private bool _pageReady;
    private string? _openWhenReady;

    private void OpenPanel(string why)
    {
        if (!_panelReady)
        {
            // A start from the Start menu asks to open the panel the moment Sidebar is up, while the panel's web UI
            // is still being created; opening the window then made WebView2 fail ("Value does not fall within the
            // expected range"). The request waits until the panel is ready.
            _openWhenReady = why;
            return;
        }
        if (_panel is null || _panel.IsOpen) return;
        // Opened the moment the page reported "ready" (a second start from the Start menu right after the first),
        // the panel stayed empty, also for every later open: the web UI gets two seconds to settle first.
        var settle = _pageReadyAt + TimeSpan.FromSeconds(2) - DateTime.UtcNow;
        if (settle > TimeSpan.Zero)
        {
            Log.Info($"[panel] {why}: opens in {settle.TotalMilliseconds:0} ms, once the web UI has settled");
            _settleTimer?.Stop();
            _settleTimer = new System.Windows.Threading.DispatcherTimer { Interval = settle };
            _settleTimer.Tick += (_, _) => { _settleTimer?.Stop(); _settleTimer = null; OpenPanel(why); };
            _settleTimer.Start();
            return;
        }
        Log.Info($"[panel] opened by {why}");
        _games?.ForgetIfClosed();
        PushState();
        _panel.SlideDelayMs = _engines.FrameGenActive ? 250 : 0;
        // Started from the Start menu: Windows hands the focus back to the previous window a moment later.
        if (why.StartsWith("second start") || why.StartsWith("--open")) _panel.StartGrace = TimeSpan.FromSeconds(2);
        _panel.Open(_games?.Current?.Window ?? IntPtr.Zero);
        CheckDevices(); // a wrong output is shown as soon as the panel is there
    }

    private void ClosePanel()
    {
        if (_panel?.IsOpen == true) Log.Info("[panel] closed (hotkey, button or the panel itself)");
        _panel?.Close(returnFocus: true);
        // The setup page stays until "Done" (or "Continue without them"): hidden with the panel, it shows again the next
        // time the panel opens.
    }

    private void OnUiMessage(JsonElement msg)
    {
        var type = msg.TryGetProperty("type", out var t) ? t.GetString() : null;
        var exe = _games?.Current?.Exe;
        switch (type)
        {
            case "ready":
                PushShaders();
                PushState();
                // A Start menu start asked to open the panel while its page was still loading: opened now. Opened before
                // the page was there, the panel stayed invisible, also for every later open.
                _pageReady = true;
                _pageReadyAt = DateTime.UtcNow;
                OpenIfWaiting();
                break;
            case "pad" when ReadsPage && msg.TryGetProperty("buttons", out var pb) && pb.TryGetUInt16(out var pageButtons):
                RawPad.FromPage(pageButtons);
                if (msg.TryGetProperty("sticks", out var sticks) && sticks.ValueKind == JsonValueKind.Array && sticks.GetArrayLength() == 6)
                {
                    short Axis(int i, int sign) => (short)Math.Clamp(sticks[i].GetDouble() * 32767 * sign, -32767, 32767);
                    PadSources.Set(PadSources.Page, new Native.XINPUT_GAMEPAD
                    {
                        wButtons = msg.TryGetProperty("only", out var only) && only.TryGetUInt16(out var pure) ? pure : pageButtons,
                        sThumbLX = Axis(0, 1), sThumbLY = Axis(1, -1), sThumbRX = Axis(2, 1), sThumbRY = Axis(3, -1), // down is positive on a page
                        bLeftTrigger = (byte)Math.Clamp(sticks[4].GetDouble() * 255, 0, 255), bRightTrigger = (byte)Math.Clamp(sticks[5].GetDouble() * 255, 0, 255),
                    });
                }
                break;
            case "mess":
                long M(string n) => msg.TryGetProperty(n, out var v) && v.TryGetInt64(out var l) ? l : 0;
                Log.Info($"[measure] {(msg.TryGetProperty("key", out var mk) ? mk.GetString() : "")} read {DateTimeOffset.FromUnixTimeMilliseconds(M("at")).ToLocalTime():HH:mm:ss.fff}: window +{M("ui") - M("at")}, page +{M("page") - M("at")}, drawn +{M("drawn") - M("at")}, back +{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - M("at")} ms");
                break;
            case "close":
                ClosePanel();
                break;
            case "overlayHidePick":
            {
                // The user picks the program's .exe; the overlay never shows in it.
                var picked = _panel?.PickFiles("Hide the overlay in", "Programs (*.exe)|*.exe");
                if (picked is { Length: > 0 })
                {
                    foreach (var file in picked) _profiles.SetOverlayHidden(System.IO.Path.GetFileName(file), true);
                    _engines.SetOverlayHidden(_profiles.OverlayHidden);
                    Log.Info($"[overlay] hidden in {string.Join(", ", picked.Select(System.IO.Path.GetFileName))}");
                    ApplyCurrent();
                }
                PushState();
                break;
            }
            case "overlayHide" when msg.TryGetProperty("exe", out var hideExe) && hideExe.GetString() is { Length: > 0 } hx
                                    && msg.TryGetProperty("hidden", out var hideOn):
                _profiles.SetOverlayHidden(hx, hideOn.GetBoolean());
                _engines.SetOverlayHidden(_profiles.OverlayHidden);
                Log.Info($"[overlay] {(hideOn.GetBoolean() ? "hidden in" : "shown again in")} {hx}");
                ApplyCurrent();
                PushState();
                break;
            case "lsScale" when _profiles.Effective(_games?.Current?.Exe) is { LsEnabled: true, ScaleStart: "manual" }:
                _engines.ScaleNow();
                ClosePanel();
                break;
            case "lsAgain" when _games?.Current is { } tryGame:
                _scaling?.TryAgain(tryGame.Exe);
                ClosePanel(); // it scales with the panel closed
                break;
            case "overlayResetPct":
                ClosePanel();
                _engines.ResetOnePercentLow(fromPanel: true);
                break;
            case "look" when msg.TryGetProperty("value", out var look) && look.ValueKind == System.Text.Json.JsonValueKind.String:
                _profiles.Look = look.GetString()!;
                PushState();
                break;
            case "padKeys" when msg.TryGetProperty("value", out var pad):
                _padNote = pad.ValueKind == JsonValueKind.True ? "asking" : "";
                _controller?.Capture(_padNote == "asking");
                _shortcut?.Capture(false);
                _shortcutNote = "";
                PushState();
                break;
            case "xboxTwice" when msg.TryGetProperty("value", out var twice):
                _profiles.XboxTwice = twice.ValueKind == JsonValueKind.True;
                SetXboxTwice(_profiles.XboxTwice);
                PushState();
                break;
            case "padRemove": // only the controller's: the keyboard always has one
                _controller?.Capture(false);
                _padNote = "";
                SetPadButtons(PadChord.None);
                PushState();
                break;
            case "panelKeys" when msg.TryGetProperty("value", out var ask):
                _shortcutNote = ask.ValueKind == JsonValueKind.True ? "asking" : "";
                _shortcut?.Capture(_shortcutNote == "asking");
                _controller?.Capture(false);
                _padNote = "";
                PushState();
                break;
            // The panel asks for a new shortcut: the present one rests meanwhile, so it can be pressed again.
            case "resetPctCapture":
                _hotkey?.SetReset(0, 0);
                break;
            case "resetPctShortcut" when msg.TryGetProperty("modifiers", out var pm) && pm.TryGetUInt32(out var mods)
                                         && msg.TryGetProperty("key", out var pk) && pk.TryGetUInt32(out var vk):
                // Taken by another program: the one before stays.
                _resetPctTaken = vk != 0 && _hotkey is not null && !_hotkey.SetReset(mods, vk);
                if (_resetPctTaken) Log.Info($"[overlay] shortcut {HotkeyService.Describe(mods, vk)} is used by another program");
                else _profiles.ResetPctShortcut = (vk == 0 ? 0 : mods, vk);
                ApplyResetShortcut();
                PushState();
                break;
            case "resetPctCancel":
                ApplyResetShortcut();
                break;
            case "surroundFormat" when msg.TryGetProperty("rate", out var fr) && msg.TryGetProperty("bits", out var fb) && msg.TryGetProperty("buffer", out var fm)
                                       && fr.ValueKind == JsonValueKind.Number && fb.ValueKind == JsonValueKind.Number && fm.ValueKind == JsonValueKind.Number:
                _engines.SetSurroundFormat(fr.GetInt32(), fb.GetInt32(), fm.GetInt32());
                Dispatcher.BeginInvoke(PushState);
                break;
            case "eqSlot" when msg.TryGetProperty("slot", out var eqs) && eqs.TryGetInt32(out var slotNo):
                _engines.SetEqSlot(slotNo);
                // The slot is switched on the audio thread: send the new state once it is done.
                _ = Task.Delay(300).ContinueWith(_ => Dispatcher.Invoke(PushState));
                break;
            case "surroundOption" when msg.TryGetProperty("name", out var on) && msg.TryGetProperty("value", out var ov):
                _engines.SetSurroundOption(on.GetString() ?? "", ov.ValueKind == JsonValueKind.True);
                Dispatcher.BeginInvoke(PushState);
                break;
            case "gainLive" when msg.TryGetProperty("value", out var gl) && gl.TryGetInt32(out var gainDb):
                _engines.SetRoomGain(gainDb); // the "set" that follows saves it
                break;
            case "eqSearch" when msg.TryGetProperty("query", out var eqq):
            {
                var query = eqq.GetString() ?? "";
                _ = Task.Run(async () =>
                {
                    object reply;
                    try
                    {
                        var found = await Audio.AutoEqDatabase.SearchAsync(query);
                        reply = new { type = "eqResults", items = found.Select(f => new { name = f.Name, source = f.Source, path = f.Path }).ToArray() };
                    }
                    catch (Exception ex)
                    {
                        Log.Error("[surround] AutoEq list could not be downloaded", ex);
                        reply = new { type = "eqResults", items = Array.Empty<object>(), error = "Could not download the AutoEq list - check the internet connection." };
                    }
                    await Dispatcher.InvokeAsync(() => _panel?.Send(reply));
                });
                break;
            }
            case "eqUse" when msg.TryGetProperty("path", out var eqp) && msg.TryGetProperty("name", out var eqn):
            {
                var path = eqp.GetString() ?? "";
                var name = eqn.GetString() ?? "";
                _ = Task.Run(async () =>
                {
                    object reply;
                    try
                    {
                        var text = await Audio.AutoEqDatabase.ProfileAsync(path);
                        reply = _engines.SetEqProfile(name, text)
                            ? new { type = "eqDone", ok = true, name, error = (string?)null }
                            : new { type = "eqDone", ok = false, name, error = (string?)"This profile has no filters Sidebar can use." };
                    }
                    catch (Exception ex)
                    {
                        Log.Error("[surround] AutoEq profile could not be downloaded", ex);
                        reply = new { type = "eqDone", ok = false, name, error = (string?)"Could not download this profile." };
                    }
                    await Dispatcher.InvokeAsync(() => { _panel?.Send(reply); PushState(); });
                });
                break;
            }
            case "eqImport":
            {
                var files = _panel?.PickFiles("Import headphone correction (AutoEq ParametricEQ.txt)", "AutoEq profile (*.txt)|*.txt");
                if (files is null || files.Length == 0) break;
                string text;
                try { text = System.IO.File.ReadAllText(files[0]); } catch { text = ""; }
                var name = System.IO.Path.GetFileNameWithoutExtension(files[0]).Replace(" ParametricEQ", "");
                var ok = _engines.SetEqProfile(name, text);
                _panel?.Send(new { type = "eqDone", ok, name, error = ok ? null : "Not an AutoEq ParametricEQ.txt" });
                PushState();
                break;
            }
            case "headphonesDevice" when msg.TryGetProperty("value", out var hd) && hd.ValueKind == JsonValueKind.String:
                _engines.SetHeadphonesDevice(hd.GetString()!);
                Dispatcher.BeginInvoke(PushState);
                break;
            case "outputMode" when msg.TryGetProperty("output", out var om) && om.ValueKind == JsonValueKind.String
                                   && msg.TryGetProperty("mode", out var mm) && mm.ValueKind == JsonValueKind.String:
                _engines.SetOutputMode(om.GetString()!, mm.GetString()!);
                break;
            case "asioDriver" when msg.TryGetProperty("value", out var ad) && ad.ValueKind == JsonValueKind.String:
                _engines.SetAsioDriver(ad.GetString()!);
                Dispatcher.BeginInvoke(PushState);
                break;
            case "importRooms":
            {
                var files = _panel?.PickFiles("Import HeSuVi presets", "HeSuVi presets (*.wav)|*.wav");
                if (files is null || files.Length == 0) break;
                var (last, skipped) = SurroundEngine.ImportRooms(files);
                if (last is not null && _profiles.TrySet(exe, "surroundRoom", JsonSerializer.SerializeToElement(last))) ApplyCurrent();
                _panel?.Send(new { type = "roomsImported", added = files.Length - skipped.Count, skipped });
                PushState();
                break;
            }
            case "removeRoom" when msg.TryGetProperty("value", out var rr) && rr.ValueKind == JsonValueKind.String:
                if (SurroundEngine.RemoveRoom(rr.GetString()!) && _profiles.Effective(exe).SurroundRoom == rr.GetString()
                    && _profiles.TrySet(exe, "surroundRoom", JsonSerializer.SerializeToElement("Studio Small - WDR Control Room 1"))) ApplyCurrent();
                PushState();
                break;
            case "fixChain":
                _engines.FixSurroundChain();
                _lastChainProblem = "?";
                break;
            case "fixOutput":
                // Checked again right after the fix: the warning goes only if the output is really right now.
                _engines.FixOutput(() => Dispatcher.BeginInvoke(CheckAfterFix));
                break;
            case "shaderParams":
            {
                PushShaderParams(_profiles.Effective(exe).ShaderPreset);
                break;
            }
            case "shaderImport":
            {
                // As WinGlass's "Import custom...": the file stays where it is, WinGlass compiles it.
                // Chosen from the list ("Recent imports"), it is imported again, as there.
                if (msg.TryGetProperty("id", out var sir) && sir.GetString() is { } recent && ShaderImports.IsId(recent))
                {
                    ShaderImport(exe, [ShaderImports.PathOf(recent)]);
                    break;
                }
                var picked = _panel?.PickFiles("Import a shader", "Slang presets or shaders (*.slangp;*.slang)|*.slangp;*.slang");
                if (picked is not { Length: > 0 }) break;
                ShaderImport(exe, picked);
                break;
            }
            case "components":
                PushComponents();
                break;
            case "openComponent" when msg.TryGetProperty("id", out var cid):
                Components.Open(cid.GetString() ?? "");
                break;
            case "shaderProfiles":
                PushShaderProfiles();
                break;
            case "shaderProfileSaveAs":
                if (_panel?.PickSave("Save profile as", "WinGlass Profiles (*.sgp)|*.sgp", "sgp", ShaderProfile.FileName(_profiles.Effective(exe))) is { } saveAs) SaveShaderProfile(exe, saveAs);
                break;
            case "shaderProfileLoad":
            {
                var file = msg.TryGetProperty("id", out var sln) && sln.ValueKind == JsonValueKind.String ? sln.GetString()
                    : _panel?.PickFiles("Load profile", "WinGlass Profiles (*.sgp)|*.sgp|All Files (*.*)|*.*") is { Length: > 0 } picked ? picked[0] : null;
                if (file is not null) LoadShaderProfile(exe, file);
                break;
            }
            case "shaderFavorite" when msg.TryGetProperty("id", out var sfi) && sfi.ValueKind == JsonValueKind.String && msg.TryGetProperty("on", out var sfo):
                ShaderFavorites.Set(sfi.GetString()!, sfo.ValueKind == JsonValueKind.True);
                PushShaders();
                break;
            case "shaderSnapshot":
            {
                // As in WinGlass: it asks where to save the picture.
                if (_panel?.PickSave("Take Snapshot", "PNG (*.png)|*.png", "png", FileName(_games?.Current?.Name, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"))) is not { } file) break;
                var note = _engines.ShaderSnapshot(file) ? "" : "Turn on the shader first";
                _panel?.Send(new { type = "shaderSnapshot", note });
                break;
            }
            case "resetAll":
                // Everything back to how Sidebar comes: global settings, every per-game profile, the sound chain's choices.
                // Kept: start with Windows, the setup, imported rooms and headphone corrections (files, not settings).
                _profiles.ResetAll();
                if (_shortcut is not null) _shortcut.Keys = _profiles.PanelKeys;
                ControllerService.Shortcut = _profiles.PadButtons;
                SetXboxTwice(_profiles.XboxTwice);
                _engines.ResetSettings();
                ApplyCurrent();
                PushState();
                break;
            case "resetPlugin" when msg.TryGetProperty("value", out var rp) && rp.GetString() is { } plugin:
                // One plugin back to its defaults (global and per-game); the sound plugin's chain choices too.
                _profiles.ResetPlugin(plugin);
                if (plugin == "sound") _engines.ResetSettings();
                ApplyCurrent();
                PushState();
                break;
            case "setupDone":
                try { System.IO.File.WriteAllText(SetupFlag, DateTime.Now.ToString("O")); } catch { }
                _showSetup = false;
                if (_panel is not null) _panel.StayOpen = false;
                PushState();
                break;
            case "setMany" when msg.TryGetProperty("values", out var many) && many.ValueKind == JsonValueKind.Object:
            {
                // Several settings at once (Sound page: output and mode together): applied in one go, so the engines
                // switch straight from the old state to the new one, with nothing in between to hear.
                var changed = false;
                foreach (var p in many.EnumerateObject()) changed |= _profiles.TrySet(exe, p.Name, p.Value);
                // Channels are exchanged while the sound plays on: nothing is switched (else the engine says so itself).
                var channelsOnly = many.EnumerateObject().All(p => p.Name is "swapSideRear" or "surroundMap" or "surroundMap51" or "surroundMapStereo");
                if (changed) { if (!channelsOnly) ShowSwitching(); ApplyCurrent(); }
                PushState();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(300); Dispatcher.BeginInvoke(() => CheckDevices());
                    Thread.Sleep(1200); Dispatcher.BeginInvoke(() => CheckDevices());
                    Dispatcher.BeginInvoke(PushState);
                });
                break;
            }
            case "set" when msg.TryGetProperty("key", out var k) && msg.TryGetProperty("value", out var v):
                if (_profiles.TrySet(exe, k.GetString() ?? "", v))
                {
                    if (k.GetString() == "lsEnabled" && _games?.Current is { } lsGame) _scaling?.Switched(lsGame.Exe);
                    if (k.GetString() is "surround" or "surroundMode" or "surroundDevice" or "surroundAsio" or "surroundRoom")
                        ShowSwitching(); // at once, before the sound engine gets to it
                    ApplyCurrent();
                }
                PushState();
                // Surround switched: check the Windows output once it has been set (the engines switch in the background).
                if (k.GetString() is "surround" or "surroundMode" or "surroundDevice" or "surroundAsio")
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        Thread.Sleep(300); Dispatcher.BeginInvoke(() => CheckDevices());
                        Thread.Sleep(1200); Dispatcher.BeginInvoke(() => CheckDevices());
                        // The engines have the new output by now: its own headphone correction shows.
                        Dispatcher.BeginInvoke(PushState);
                    });
                break;
            case "perGame" when exe is not null && msg.TryGetProperty("value", out var on):
                _profiles.SetPerGame(exe, on.ValueKind == JsonValueKind.True);
                ApplyCurrent();
                PushState();
                break;
            case "cursor" when msg.TryGetProperty("value", out var cu):
                _cursorNote = "";
                if (cu.ValueKind == JsonValueKind.True && _games?.Current is { } over && Native.IsWindow(over.Window) && CursorEndsIn(over)
                    && (Native.InFront(Native.PidOf(over.Window)) || _panel?.OpenedOver(over.Window) == true))
                {
                    if (!over.Exe.Equals(_cursorRefusedOver, StringComparison.OrdinalIgnoreCase))
                    {
                        _cursorRefusedOver = over.Exe;
                        _cursorNote = "Not in games \u00b7 a launcher? Switch it on once more";
                        PushState();
                        break;
                    }
                    _cursorWantedOver = over.Exe;
                    Log.Info($"[cursor] {over.Exe}: switched on a second time, stays on there");
                }
                SetCursor(cu.ValueKind == JsonValueKind.True);
                PushState();
                break;
            case "autostart" when msg.TryGetProperty("value", out var a):
                Autostart.Set(a.ValueKind == JsonValueKind.True);
                _autostartOn = Autostart.IsEnabled();
                PushState();
                break;
            case "quit":
                Quit();
                break;
        }
    }

    /// <summary>
    /// The chosen sound output is not connected: the profile changes to another one, in that one's own mode (Normal
    /// if it never had one), as if it had been chosen on the Sound page. The only place that does this, so the panel
    /// and the audio always agree. True if the profile changed.
    /// </summary>
    private bool ConnectedOutput()
    {
        if (!_engines.DevicesKnown) return false;
        var exe = _games?.Current?.Exe;
        var s = _profiles.Effective(exe);
        var devices = _engines.HeadphoneDevices();
        string? missing = null;
        // An ASIO driver as the output (in any mode): missing if it is not installed, or if the engine could not open
        // it (it stays installed while its interface is unplugged).
        var speakers = s.Surround && s.SurroundMode.StartsWith("speakers") && !SurroundEngine.RealOnWindows(s);
        var asio = speakers ? (s.SurroundAsio != "" ? s.SurroundAsio : _engines.AsioDriver ?? "")
            : s.SurroundDevice.StartsWith("asio:") ? s.SurroundDevice["asio:".Length..] : null;
        var asioGone = asio is not null && _engines.AsioGone(asio);
        if (asio is not null)
        {
            if (asioGone || !SurroundEngine.AsioDrivers().Contains(asio)) missing = asio == "" ? "no ASIO driver" : asio;
        }
        // No output chosen yet (a profile from before the Output setting): Windows could still be on Hi-Fi Cable from
        // the last session, which gives no sound without surround. It gets a real device, like a missing one.
        else if (s.SurroundDevice == "")
            missing = "(none chosen yet)";
        // The device just chosen in Windows counts as there for 10 s, until the device list has caught up; one the
        // engine found gone (checked live) is missing even if the list still has it.
        else
        {
            var justChosen = s.SurroundDevice == _windowsChose && DateTime.UtcNow - _windowsChoseAt < TimeSpan.FromSeconds(10);
            var gone = _engines.GoneSoundDevice == s.SurroundDevice;
            if (gone || (!justChosen && !devices.Any(d => d.Id == s.SurroundDevice))) missing = s.SurroundDevice;
        }
        if (missing is null) { _missingId = null; return false; }
        // Missing for 3 s in a row before it is replaced: while Sidebar sets the headphones' format for surround,
        // Windows reports them as not active for a moment (that replaced connected headphones).
        // The engine has already waited for an ASIO interface.
        if (!asioGone && (s.SurroundDevice != "" || speakers))
        {
            var now = DateTime.UtcNow;
            if (_missingId != missing) { _missingId = missing; _missingAt = now; }
            // Nothing going on that could explain it: unplugged, so 1 s is enough.
            var wait = _missingAt + TimeSpan.FromSeconds(_engines.SoundUnsettled ? 3 : 1) - now;
            if (wait > TimeSpan.Zero)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(wait + TimeSpan.FromMilliseconds(200));
                    Dispatcher.BeginInvoke(() => { if (ConnectedOutput()) ApplyCurrent(); });
                });
                return false;
            }
        }
        _missingId = null;
        // An ASIO output is missing: any Windows device will do, also the one the profile still names.
        var other = _engines.ReplacementOutput(asio is not null ? null : s.SurroundDevice);
        if (other is null) return false; // nothing else there: stays as it is
        if (asioGone) _engines.ClearAsioGone(); // choosing the interface again tries it again
        var mode = _engines.SurroundModeOf(other);
        var el = (object v) => System.Text.Json.JsonSerializer.SerializeToElement(v);
        _profiles.TrySet(exe, "surroundDevice", el(other));
        SetMode(exe, mode);
        var name = devices.FirstOrDefault(d => d.Id == other).Name ?? other;
        Log.Info($"[surround] output not connected ({missing}): changed to {name} ({ModeName(mode)})");
        PushState();
        return true;
    }

    // Sidebar follows an output chosen in Windows; at most 4 reactions in 20 s (never a loop with another program).
    private readonly Queue<DateTime> _followed = new();
    private string? _windowsChose; // the device last chosen in Windows
    private string? _missingId;    // the output found missing, and since when (replaced after 3 s)
    private DateTime _missingAt;
    private DateTime _windowsChoseAt;
    private bool _followPaused;

    /// <summary>
    /// The output was changed in Windows: a real device becomes the Sound page's output, in its own mode (Virtual
    /// Surround switches Windows on to Hi-Fi Cable). Hi-Fi Cable chosen by hand while the mode is Normal would give no
    /// sound: Windows goes back to the profile's output, if one is connected. Nothing else there: left as it is.
    /// </summary>
    /// <summary>"Switching ..." on the Sound page now, without asking Windows (which can be slow while it switches).</summary>
    private void ShowSwitching() => Dispatcher.BeginInvoke(() =>
    {
        _lastOutputProblem = "switching";
        _panel?.Send(new { type = "outputCheck", device = "", problem = (string?)null, fix = (string?)null, switching = true });
    });

    // A Windows device in its own mode ("normal", "virtual", "5.1", "7.1").
    private static bool IsReal(string mode) => mode is "5.1" or "7.1";
    private static string ModeName(string mode) => mode == "virtual" ? "Virtual Surround" : IsReal(mode) ? "Real Surround " + mode : "Stereo";
    private void SetMode(string? exe, string mode)
    {
        var el = (object v) => System.Text.Json.JsonSerializer.SerializeToElement(v);
        if (mode == "virtual") _profiles.TrySet(exe, "surroundMode", el("headphones"));
        if (IsReal(mode))
        {
            _profiles.TrySet(exe, "surroundMode", el(mode == "5.1" ? "speakers51" : "speakers71"));
            _profiles.TrySet(exe, "surroundAsio", el(SurroundEngine.NoAsio));
        }
        _profiles.TrySet(exe, "surround", el(mode == "virtual" || IsReal(mode)));
    }

    private void WindowsOutputChanged(string id, bool cable, string name)
    {
        var now = DateTime.UtcNow;
        while (_followed.Count > 0 && now - _followed.Peek() > TimeSpan.FromSeconds(20)) _followed.Dequeue();
        if (_followed.Count >= 4)
        {
            if (!_followPaused) Log.Info("[surround] the Windows output keeps changing: Sidebar stops following it for now");
            _followPaused = true;
            return;
        }
        _followPaused = false;

        var exe = _games?.Current?.Exe;
        var s = _profiles.Effective(exe);
        var devices = _engines.HeadphoneDevices();
        if (cable)
        {
            if (s.Surround) { Log.Info("[surround] follow: Hi-Fi Cable with surround on, nothing to do"); return; }
            var back = devices.Any(d => d.Id == s.SurroundDevice) ? s.SurroundDevice : _engines.ReplacementOutput(null);
            if (back is null) { Log.Info("[surround] follow: Hi-Fi Cable with Normal, but no other device to go back to"); return; }
            _followed.Enqueue(now);
            _engines.ExpectSoundSwitch(); // "Switching ..." on the Sound page
            Log.Info("[surround] follow: Hi-Fi Cable chosen while the mode is Normal: back to the output");
            _engines.SetWindowsOutput(back);
            CheckDevices();
            return;
        }
        // Windows plays to it, so it is there: no need to wait for the device list.
        var device = (Id: id, Name: name);
        _windowsChose = id;
        _windowsChoseAt = DateTime.UtcNow;
        var mode = _engines.SurroundModeOf(id);
        var current = !s.Surround || s.SurroundMode == "passthrough" ? "normal" : s.SurroundMode == "headphones" ? "virtual" : "real";
        if (id == s.SurroundDevice && mode == current && mode == "normal") { Log.Info($"[surround] follow: {device.Name} is already the output"); return; }
        _followed.Enqueue(now);
        _engines.ExpectSoundSwitch(); // "Switching ..." on the Sound page
        var el = (object v) => System.Text.Json.JsonSerializer.SerializeToElement(v);
        _profiles.TrySet(exe, "surroundDevice", el(id));
        SetMode(exe, mode);
        Log.Info($"[surround] follow: output is now {device.Name} ({ModeName(mode)})");
        // Already Virtual Surround on this device (Windows was set to it directly): Windows back to Hi-Fi Cable.
        if (id == s.SurroundDevice && ((mode == "virtual" && current == "virtual") || (IsReal(mode) && SurroundEngine.RealOnWindows(s)))) _engines.FixOutput();
        else ApplyCurrent();
        PushState();
        CheckDevices();
    }

    private void ApplyCurrent()
    {
        ConnectedOutput();
        var game = _games?.Current;
        _engines.Apply(game, _profiles.Effective(game?.Exe));
        ApplyResetShortcut();
    }

    private void SetPadButtons(int buttons)
    {
        _profiles.PadButtons = buttons;
        ControllerService.Shortcut = _profiles.PadButtons;
        Log.Info($"[controller] shortcut: {(ControllerService.Shortcut == PadChord.None ? "none" : PadChord.Describe(ControllerService.Shortcut))}");
    }

    private bool _resetPctTaken;

    /// <summary>The shortcut for "Reset 1% low" is only taken while the 1% low is on.</summary>
    private void ApplyResetShortcut()
    {
        var (mods, key) = _profiles.ResetPctShortcut;
        if (!_profiles.Effective(_games?.Current?.Exe).OverlayOnePct) key = 0;
        if (_hotkey?.SetReset(mods, key) == false)
            Log.Once("reset-pct", $"[overlay] shortcut {HotkeyService.Describe(mods, key)} is used by another program");
    }


    private void PushState()
    {
        var game = _games?.Current;
        _panel?.SetLook(_profiles.Look);
        _panel?.Send(new
        {
            type = "state",
            look = _profiles.Look,
            game = game is null ? null : new { name = game.Name, exe = game.Exe },
            overlayHidden = _profiles.OverlayHidden,
            scalingOff = _scaling?.Asked(game?.Exe) == true,
            resetPctShortcut = _profiles.ResetPctShortcut is { Key: not 0 } sc ? HotkeyService.Describe(sc.Modifiers, sc.Key) : null,
            resetPctTaken = _resetPctTaken,
            perGame = _profiles.UsesPerGame(game?.Exe),
            settings = _profiles.Effective(game?.Exe),
            status = _engines.Status(),
            tdp = _engines.TdpSupport is { } tdp ? new { ok = tdp.Ok, min = tdp.Min, max = tdp.Max, own = tdp.Own, reason = tdp.Reason } : null,
            rooms = SurroundEngine.Rooms().Select(r => new { id = r.Id, name = r.Name }).ToArray(),
            asioDrivers = SurroundEngine.AsioDrivers(),
            asioStopped = _engines.AsioStopped,
            asioDriver = _engines.AsioDriver,
            // null until Sidebar has looked once (right after the start): the panel says "Looking for devices ..."
            headphoneDevices = _engines.DevicesKnown ? _engines.HeadphoneDevices().Select(d => new { id = d.Id, name = d.Name }).ToArray() : null,
            headphonesDevice = _engines.HeadphonesDevice,
            outputModes = _engines.OutputModes,
            surroundOptions = new { volumeKeys = _engines.SurroundOptions.VolumeKeys, autoReconnect = _engines.SurroundOptions.AutoReconnect,
                                    eq = _engines.SurroundOptions.EqEnabled, eqName = _engines.SurroundOptions.EqName,
                                    eqSlot = _engines.SurroundOptions.EqSlot, eqSlots = _engines.SurroundOptions.EqSlotNames },
            surroundFormat = new { rate = _engines.SurroundFormat.Rate, bits = _engines.SurroundFormat.Bits, buffer = _engines.SurroundFormat.BufferSamples,
                windowsRate = _engines.CableFormat?.Rate ?? 0, windowsBits = _engines.CableFormat?.Bits ?? 0 },
            cursor = new { on = _cursor?.On == true, note = _cursorNote },
            autostart = _autostartOn,
            hotkey = HotkeyService.Describe(_profiles.PanelKeys),
            hotkeyNote = _shortcutNote,
            padShortcut = PadChord.Describe(_profiles.PadButtons),
            padNote = _padNote,
            xboxTwice = _profiles.XboxTwice,
            version = VersionText,
            showSetup = _showSetup,
            // For the FPS limit and the adaptive target: the refresh rate of the game's monitor.
            refreshRate = FrameGen.Presenter.RefreshRate(game?.Window ?? Native.GetDesktopWindow()),
            // For "Preferred GPU" and "Output display".
            gpus = _gpus.Value.Select(g => new { value = g.Value, label = g.Label, name = g.Name }),
            displays = FrameGen.Presenter.Displays().Select(d => new
            {
                id = d.Device,
                name = $"{d.Device.Replace(@"\\.\", "")} \u00b7 {d.Width}\u00d7{d.Height}{(d.Primary ? " (primary)" : "")}",
            }).ToArray(),
        });
    }

    // The component check reads the audio devices, Steam's libraries and the registry: it runs in the background and the
    // panel gets the last result at once (it ran on the panel's thread when it opened, which made opening slow).
    private object? _componentsCache;
    private Action? _afterComponents; // the first setup opens the panel once the programs are known
    private int _componentsRunning;

    private void PushComponents()
    {
        if (_componentsCache is not null) _panel?.Send(_componentsCache);
        if (Interlocked.Exchange(ref _componentsRunning, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var fresh = new
                {
                    type = "components",
                    items = Components.Check().Select(c => new { id = c.Id, name = c.Name, purpose = c.Purpose, found = c.Found, detail = c.Detail, action = c.Action is not null, actionLabel = c.ActionLabel }).ToArray(),
                };
                Dispatcher.BeginInvoke(() =>
                {
                    _componentsCache = fresh;
                    _panel?.Send(fresh);
                    var open = _afterComponents;
                    _afterComponents = null;
                    open?.Invoke();
                });
            }
            catch (Exception ex) { Log.Error("component check failed", ex); }
            finally { Volatile.Write(ref _componentsRunning, 0); }
        });
    }

    private int _checkingImports;

    /// <summary>An imported shader whose file was deleted leaves the list by itself: checked at the start and while the panel is open.</summary>
    private void CheckImports()
    {
        if (Interlocked.Exchange(ref _checkingImports, 1) == 1) return;
        Task.Run(() =>
        {
            try { if (ShaderImports.DropMissing()) Dispatcher.BeginInvoke(PushShaders); }
            catch (Exception ex) { Log.Error("[shader] the imported shaders could not be checked", ex); }
            finally { Volatile.Write(ref _checkingImports, 0); }
        });
    }

    /// <summary>All presets for the browser: WinGlass's own and the user's imported ones.</summary>
    private void PushShaders() =>
        _panel?.Send(new { type = "shaders", items = ShaderEngine.Presets.Select(p => p.Category + "/" + p.Name).ToArray(), imports = ShaderImports.Ids(), favorites = ShaderFavorites.All() });

    /// <summary>The adjustable parameters of a preset (with the preset's own defaults), for the sliders.</summary>
    private void PushShaderParams(string preset)
    {
        void Push(string? error) => _panel?.Send(new
        {
            type = "shaderParams",
            preset,
            error,
            items = ShaderEngine.Parameters(preset).Select(p => new { name = p.Name, desc = p.Description, min = p.Min, max = p.Max, def = p.Default, step = p.Step, passes = p.Passes }).ToArray(),
        });
        if (!ShaderImports.Is(preset)) { Push(null); return; }
        // An imported one is compiled first if it is not known here yet (a profile from another PC).
        Task.Run(() =>
        {
            var error = ShaderImports.Ensure(ShaderImports.PathOf(preset));
            Dispatcher.BeginInvoke(() => Push(error));
        });
    }

    private void ShaderImport(string? exe, string[] files)
    {
        _panel?.Send(new { type = "shaderImport", busy = true, error = (string?)null });
        Task.Run(() =>
        {
            string? chosen = null;
            var problems = new List<string>();
            foreach (var file in Enumerable.Reverse(files)) // the first one picked ends up at the top of the list and is chosen
            {
                if (ShaderImports.Import(file) is { } error) problems.Add($"{System.IO.Path.GetFileName(file)}: {error}");
                else chosen = ShaderImports.Category + "/" + file;
            }
            Dispatcher.BeginInvoke(() =>
            {
                if (chosen is not null && _profiles.TrySet(exe, "shaderPreset", JsonSerializer.SerializeToElement(chosen))) ApplyCurrent();
                PushShaders();
                PushState();
                PushShaderParams(_profiles.Effective(exe).ShaderPreset);
                _panel?.Send(new { type = "shaderImport", busy = false, error = problems.Count > 0 ? string.Join("\n", problems) : null });
            });
        });
    }

    /// <summary>"Recent profiles". error: why the last one could not be loaded or saved.</summary>
    private void PushShaderProfiles(string? error = null) => Task.Run(() =>
    {
        try
        {
            var recent = ShaderProfiles.Recent().ToArray();
            Dispatcher.BeginInvoke(() => _panel?.Send(new { type = "shaderProfiles", recent, error }));
        }
        catch (Exception ex) { Log.Error("[shader] the profiles could not be listed", ex); }
    });

    /// <summary>A file name to begin with, so that nothing has to be typed.</summary>
    internal static string FileName(params string?[] parts)
    {
        var name = string.Join(" - ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        name = new string(name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? ' ' : c).ToArray()).Trim(' ', '.');
        return name.Length > 80 ? name[..80].Trim() : name;
    }

    private void SaveShaderProfile(string? exe, string file)
    {
        var s = _profiles.Effective(exe);
        var source = ShaderEngine.Source(s, _games?.Current?.Window ?? IntPtr.Zero);
        var saved = ShaderProfiles.Save(file, ShaderProfile.Write(s, source ?? [], ShaderEngine.Parameters(s.ShaderPreset), engine: false));
        PushShaderProfiles(saved ? null : "The profile could not be saved.");
        PushState();
    }

    private void LoadShaderProfile(string? exe, string file)
    {
        Task.Run(() =>
        {
            string text = "";
            string? problem = null;
            try
            {
                text = System.IO.File.ReadAllText(file);
                // An imported shader is compiled first if it is not known here yet: then its parameters are known.
                var path = ShaderProfile.Parse(text).LastOrDefault(e => e.Key == "ShaderPath").Value?.Replace('/', '\\');
                if (!string.IsNullOrEmpty(path) && ShaderImports.IsId(ShaderImports.Category + "/" + path)) problem = ShaderImports.Ensure(path);
            }
            catch (Exception ex) { Log.Error($"[shader] profile {file} could not be read", ex); problem = "The profile could not be read."; }
            Dispatcher.BeginInvoke(() =>
            {
                problem ??= _profiles.LoadShaderProfile(exe, text, ShaderInput.Inputs());
                if (problem is null)
                {
                    ShaderProfiles.AddRecent(file);
                    Log.Info($"[shader] profile loaded: {file}");
                    ApplyCurrent();
                }
                else Log.Info($"[shader] profile {file} not loaded: {problem}");
                PushState();
                PushShaderParams(_profiles.Effective(exe).ShaderPreset);
                PushShaderProfiles(problem);
            });
        });
    }

    /// <summary>
    /// Run by the setup at its end: the controller stays hidden during an update, and the new Sidebar takes that over. If
    /// none starts within half a minute (not wanted, setup cancelled), the controller is shown again.
    /// </summary>
    private static void ReleaseControllers()
    {
        for (var i = 0; i < 60; i++)
        {
            if (Mutex.TryOpenExisting(MutexName, out var running)) { running.Dispose(); return; }
            Thread.Sleep(500);
        }
        ControllerBridge.Release();
    }

    private void Quit()
    {
        Log.Info("Quit from the panel");
        CrashLog.Ended();
        _openWait?.Unregister(null);
        _quitWait?.Unregister(null);
        _cursor?.Dispose();
        _padFocus?.Dispose();
        _gameBar?.Dispose();
        _controller?.Dispose();
        _steamInput?.Dispose();
        _bridge?.Dispose();
        _engines.Dispose();
        _hotkey?.Dispose();
        _shortcut?.Dispose();
        _games?.Dispose();
        _panel?.Shutdown();
        _single?.ReleaseMutex();
        Shutdown();
        // Sidebar must really end, so a new start finds nothing of it (its web UI's processes included).
        new Thread(() => { Thread.Sleep(3000); Log.Info("ending (still running 3 s after quitting)"); Environment.Exit(0); }) { IsBackground = true }.Start();
    }
}
