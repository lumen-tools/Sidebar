// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sidebar.FrameGen;

/// <summary>
/// Sidebar's Lossless Scaling engine, run as its own process: Sidebar.exe --framegen key=value … with every setting
/// of Lossless Scaling (see FrameGenEngine for the keys). It captures the game content, generates frames with
/// LSFG 3.1 (if on), scales (if on) and shows the result in its own window above the game. Generated frames and the
/// real one are spread over the time between two real frames (one frame of delay, like Lossless Scaling).
/// It ends when the game window closes, or when Sidebar closes its input.
/// </summary>
internal static class FrameGenHost
{
    private const int MaxAdaptive = 9; // adaptive: up to 10× the real frame rate

    public static int Run(string[] args)
    {
        var a = args.Skip(1).Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
        string Get(string key, string fallback) => a.TryGetValue(key, out var v) ? v : fallback;
        float F(string key, float fallback) => float.TryParse(Get(key, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        int I(string key, int fallback) => int.TryParse(Get(key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
        bool B(string key) => Get(key, "0") == "1";

        IntPtr window = IntPtr.Zero;
        WindowGeometry.Saved? resized = null;
        try
        {
            window = new IntPtr(long.Parse(Get("window", "0")));
            var dll = Get("dll", "");
            var fg = Get("fg", "off");
            var adaptive = fg == "adaptive";
            var fractional = fg == "fractional";
            var fixedMultiplier = int.TryParse(fg, out var m) ? Math.Clamp(m, 2, 20) : 0;
            var fraction = Math.Clamp(F("fraction", 2.5f), 1.1f, 10f);
            var frameGen = adaptive || fractional || fixedMultiplier > 0;
            var flowScale = Math.Clamp(F("flow", 1f), 0.25f, 1f);
            var performance = Get("model", "quality") == "performance";
            var captureApi = Get("capture", "wgc");
            var target = Math.Max(30f, F("target", Presenter.RefreshRate(window)));
            var hdr = B("hdr");
            // Scale cursor: with the real pointer hidden, Sidebar draws it itself (Windows would capture the empty one);
            // otherwise the capture includes the pointer.
            var drawPointer = B("scalecursor") && B("hidecursor");
            var capture = new CaptureOptions(B("scalecursor") && !drawPointer, Math.Clamp(I("queue", 1), 0, 2), hdr,
                I("cropl", 0), I("cropt", 0), I("cropr", 0), I("cropb", 0));
            var options = new PresentOptions(
                Sync: Get("sync", "default"),
                Gsync: B("gsync"),
                MaxLatency: Math.Clamp(I("latency", 3), 1, 10),
                Scaling: Get("scaling", "none"),
                Sharpness: Math.Clamp(F("sharpness", 0.5f), 0f, 1f),
                ScaleMode: Get("smode", "auto"),
                Fit: Get("fit", "fit"),
                Factor: Math.Clamp(F("factor", 1.5f), 1f, 10f),
                Hdr: hdr,
                DrawFps: B("drawfps"),
                Display: Get("display", ""),
                ExcludeFromCapture: captureApi == "dxgi",
                LosslessDll: dll.Length > 0 ? dll : null,
                Ls1Performance: Get("ls1", "quality") == "performance");
            var multiDisplay = B("multidisplay");
            var sidebarPid = (uint)I("sidebar", 0);
            // With uiAccess of its own, the picture lives in the panel's band and is put right below the panel.
            var ownUiAccess = UiAccess.Active();
            var panelInOwnBand = I("uiaccess", 0) != 0 && !ownUiAccess;
            Log.Info($"[frame-gen] start: {string.Join(" ", args.Skip(1).Where(x => !x.StartsWith("dll=")))}");

            timeBeginPeriod(1);
            var shaders = frameGen ? LsfgShaders.Load(dll, performance) : null;

            var (device, context) = CreateDevice(Get("gpu", ""));
            using var _ = device;
            using var __ = context;

            using var presenter = new Presenter(device, window, options) { SidebarPid = sidebarPid, PanelInOwnBand = panelInOwnBand };
            Log.Info($"[frame-gen] output: {presenter.Description}, {(ownUiAccess ? "uiAccess band (above the game)" : "normal band")}");

            // Resize before scaling (Custom mode): the game window is made smaller by the factor, then scaled back up.
            // Without scaling ("Off") the window is made as large as the screen: borderless, as in Lossless Scaling.
            // While Sidebar's panel is out, Lossless Scaling is off altogether: nothing is generated or scaled and the
            // game window has its own size; once the panel has gone, the window is resized again. (The frame stays,
            // so games like RDR2 do not build a new window for it.)
            var scaled = options.Scaling != "none";
            var wantResize = options.ScaleMode == "custom" && B("resize");
            void Resize()
            {
                if (!wantResize || resized is not null || !IsWindow(window)) return;
                var mon = presenter.Monitor;
                var factor = scaled ? options.Factor : 1f;
                var (rw, rh) = ((int)Math.Round(mon.Width / factor), (int)Math.Round(mon.Height / factor));
                // The window keeps its frame and style: only its inside is placed on the screen (the frame lies off
                // the screen, behind the picture anyway). Taking the frame away made RDR2 build a new window, with
                // its frame again, each time - the picture was too tall or had bars, then Sidebar gave up resizing.
                resized = WindowGeometry.ResizeClient(window, mon.Left, mon.Top, rw, rh, borderless: false);
                Log.Info($"[frame-gen] game window resized to {rw}x{rh}{(scaled ? "" : " (no scaling)")}");
            }
            void UndoResize()
            {
                if (resized is not { } r) return;
                if (IsWindow(window)) WindowGeometry.Restore(window, r);
                resized = null;
                Log.Info("[frame-gen] game window back to its own size while the panel is out");
            }
            if (!presenter.PanelOut()) Resize();

            var closed = false;
            IFrameSource OpenSource()
            {
                IFrameSource s;
                if (captureApi == "dxgi") s = new DesktopCapture(device, window, capture);
                else
                {
                    WindowCapture.RequestBorderless();
                    s = new WindowCapture(device, window, capture);
                }
                s.Closed += () => closed = true;
                return s;
            }
            // A window that has only just been made (a game rebuilding its window) can have no size yet: Windows then
            // refuses to capture it ("wrong parameter"). Tried again for up to two seconds before giving up.
            IFrameSource source;
            for (var attempt = 1; ; attempt++)
            {
                try { source = OpenSource(); break; }
                catch (ArgumentException) when (attempt < 10 && IsWindow(window))
                {
                    Thread.Sleep(200);
                }
            }

            var scale = scaled ? (options.ScaleMode == "custom" ? options.Factor : AutoScale(presenter, source.Size)) : 1f;
            using var cursor = new CursorControl(B("clip"), B("cursorspeed"), B("hidecursor"), scale);
            using var pointerPainter = new CursorPainter(device, cursor.Original);
            var content = WindowGeometry.Content(window, capture);
            var pointerOn = false;

            // Sidebar keeps our standard input open; when Sidebar ends, it closes and the engine stops.
            var parentGone = false;
            var stopName = Get("stop", "");
            if (stopName.Length > 0)
            {
                // Started through the shell (uiAccess): Sidebar sets this event to end it; Sidebar ending ends it too.
                new Thread(() =>
                {
                    try
                    {
                        using var stop = EventWaitHandle.OpenExisting(stopName);
                        using var sidebar = Process.GetProcessById((int)sidebarPid);
                        using var sidebarGone = new ManualResetEvent(false) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(sidebar.Handle, false) };
                        WaitHandle.WaitAny([stop, sidebarGone]);
                    }
                    catch { }
                    parentGone = true;
                }) { IsBackground = true }.Start();
            }
            else new Thread(() => { try { Console.In.ReadToEnd(); } catch { } parentGone = true; }) { IsBackground = true }.Start();

            GetWindowThreadProcessId(window, out var gamePid);
            var ownPid = (uint)Environment.ProcessId;

            LsfgPipeline? pipeline = null;
            Img? plain = null; // the captured frame, without frame generation
            TimeSpan? lastTime = null;
            var showAt = 0.0; // when the last frame was shown (seconds on the clock)
            double interval = 1.0 / 60; // seconds between real frames, smoothed
            double fractionCarry = 0;
            var clock = Stopwatch.StartNew();
            var lastTrack = 0L;
            var lastLog = 0L;

            // RTSS in this window would hold the generated frames at the game's FPS limit: checked once RTSS's
            // injection delay (15 s) has passed.
            new Thread(() =>
            {
                Thread.Sleep(20000);
                try
                {
                    var hooked = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                        .Any(m => m.ModuleName.StartsWith("RTSSHooks", StringComparison.OrdinalIgnoreCase));
                    Log.Info(hooked ? "[frame-gen] RTSS is in the frame generation window: it limits the shown frames" : "[frame-gen] RTSS stays out of the frame generation window");
                    Log.Info($"[frame-gen] picture window: {presenter.Placement(window)}");
                }
                catch { }
            }) { IsBackground = true }.Start();
            var reopenFailures = 0;
            var lastHidden = false;
            uint diagFront = 0;
            var panelPause = false;
            long statUntil = 10000, statSince = 0; int statDuplicates = 0, statRecreated = 0;
            TimeSpan? statLastTime = null;
            var statXs = new List<int>(); var statYs = new List<int>(); var statSizes = new HashSet<string>(); var statGaps = new List<double>();
            long panelGoneAt = -1, lastPanelCheck = 0;
            long diagUntil = 0, diagStart = 0, diagFrames = 0, diagMaxGap = 0, diagLastFrame = 0;
            while (!parentGone && IsWindow(window))
            {
                Presenter.Pump();
                if (closed)
                {
                    // Windows ended the capture although the game window is still there (the game lost the focus to
                    // Sidebar's panel, went from full screen to the desktop, changed its display mode): frame
                    // generation does not end but captures the window again as soon as it can.
                    try { source.Dispose(); } catch { }
                    Thread.Sleep(Math.Min(2000, 250 * (reopenFailures + 1)));
                    if (parentGone || !IsWindow(window)) break;
                    try
                    {
                        closed = false;
                        source = OpenSource();
                        lastTime = null;
                        Log.Info($"[frame-gen] capture of the game window closed by Windows; captured again{(reopenFailures > 0 ? $" after {reopenFailures + 1} tries" : "")}");
                        reopenFailures = 0;
                    }
                    catch (Exception ex)
                    {
                        closed = true;
                        if (reopenFailures++ == 0) Log.Info($"[frame-gen] capture of the game window closed by Windows; capturing again failed ({ex.Message}), trying again");
                        continue;
                    }
                }
                if (clock.ElapsedMilliseconds - lastTrack > 250)
                {
                    lastTrack = clock.ElapsedMilliseconds;
                    presenter.Track(window);
                    GetWindowThreadProcessId(GetForegroundWindow(), out var frontPid);
                    if (frontPid != diagFront)
                    {
                        // The window in front changed (e.g. Sidebar's panel came or went): the next 3 seconds are
                        // measured in quarter seconds, to see what the screen does then (frames from the game,
                        // gaps, picture size, presenting).
                        RealWindowInFront(out var frontInfo);
                        Log.Info($"[frame-gen] front: {(frontPid == gamePid ? "game" : frontPid == sidebarPid ? "Sidebar" : frontPid == ownPid ? "frame generation" : frontInfo)}");
                        diagFront = frontPid;
                        diagUntil = clock.ElapsedMilliseconds + 3000;
                        diagStart = clock.ElapsedMilliseconds;
                        diagFrames = 0; diagMaxGap = 0; diagLastFrame = clock.ElapsedMilliseconds;
                    }
                    if (diagUntil > 0)
                    {
                        Log.Info($"[frame-gen]   +{clock.ElapsedMilliseconds - diagStart} ms: {diagFrames} frames, longest gap {diagMaxGap} ms, {source.Size.Width}x{source.Size.Height}, present 0x{presenter.LastPresent:X8}, {presenter.Placement(window)}");
                        diagFrames = 0; diagMaxGap = 0;
                        if (clock.ElapsedMilliseconds > diagUntil) diagUntil = 0;
                    }
                    // Sidebar in front counts as the game (Windows may keep the focus on the parked panel after it
                    // closed); while the panel is out, the picture is behind the game anyway (panelPause, below).
                    var sidebarFront = sidebarPid != 0 && frontPid == sidebarPid;
                    // Only a real window of another program sends the picture behind it: small windows, tool windows
                    // and pop-ups (a menu, the touch keyboard, Sidebar's WebView2 parts) in front of the game left the
                    // game without frame generation for a moment each time (1.3.4: "pid 16608" while the panel was open).
                    var gameInFront = frontPid == gamePid || frontPid == ownPid || sidebarFront || !RealWindowInFront(out var _frontNote);
                    // Multi display mode off: like Lossless Scaling, the output goes away while another window is in front.
                    presenter.SetVisible(!panelPause && (gameInFront || multiDisplay));
                    if (presenter.Hidden != lastHidden)
                    {
                        lastHidden = presenter.Hidden;
                        if (!panelPause) Log.Info(lastHidden ? $"[frame-gen] behind: another program is in front (pid {frontPid})" : "[frame-gen] on top of the game again");
                    }
                    if (!presenter.Hidden) presenter.KeepBelowOverlay();
                    // The pointer options only while the game itself is in front (not over Sidebar's panel).
                    content = WindowGeometry.Content(window, capture);
                    cursor.Update(frontPid == gamePid, content);
                    pointerOn = drawPointer && frontPid == gamePid;
                }

                // Sidebar's panel out: the picture goes behind the game at once (Lossless Scaling is not made for
                // anything lying over it; the panel waits a moment before it slides in). Half a second after the
                // panel has gone, when the game has its focus back and has settled, the picture comes back. With the
                // picture over the game while the panel came and went, the screen flickered for about a second.
                if (clock.ElapsedMilliseconds - lastPanelCheck >= 30)
                {
                    lastPanelCheck = clock.ElapsedMilliseconds;
                    if (presenter.PanelOut())
                    {
                        panelGoneAt = -1;
                        if (!panelPause)
                        {
                            panelPause = true;
                            presenter.SetVisible(false);
                            UndoResize();
                            Log.Info("[frame-gen] paused: Sidebar's panel is out");
                        }
                    }
                    else if (panelPause)
                    {
                        if (panelGoneAt < 0) panelGoneAt = clock.ElapsedMilliseconds;
                        else if (clock.ElapsedMilliseconds - panelGoneAt >= 500)
                        {
                            panelPause = false;
                            statUntil = clock.ElapsedMilliseconds + 10000; statSince = clock.ElapsedMilliseconds; statLastTime = null;
                            Resize();
                            lastTrack = 0; // shown again right away
                            Log.Info("[frame-gen] panel gone: frame generation shown again");
                        }
                    }
                }
                using var frame = source.Next(50);
                if (frame is null) continue;
                // Frame by frame for 10 s after each start or return: where in the window the picture was taken,
                // its size, the distance between the game's frame times, frames handed over twice, and how often
                // the capture had to start over (to find the jitter with frame generation in windowed games).
                if (clock.ElapsedMilliseconds < statUntil)
                {
                    var (fw, fh) = source.Size;
                    statXs.Add(frame.X); statYs.Add(frame.Y); statSizes.Add($"{fw}x{fh}");
                    if (statLastTime is { } slt)
                    {
                        var d = (frame.Time - slt).TotalMilliseconds;
                        statGaps.Add(d);
                        if (d < 2) statDuplicates++;
                    }
                    statLastTime = frame.Time;
                    if (clock.ElapsedMilliseconds - statSince >= 1000)
                    {
                        var g = statGaps.OrderBy(x => x).ToArray();
                        Log.Info($"[frame-gen] stats: {statXs.Count} frames, taken at x {statXs.Min()}-{statXs.Max()} y {statYs.Min()}-{statYs.Max()}, size {string.Join("/", statSizes)}, " +
                                 $"frame times {(g.Length > 0 ? $"{g[0]:0.0}/{g[g.Length / 2]:0.0}/{g[^1]:0.0} ms (min/median/max)" : "-")}, twice {statDuplicates}, capture restarted {WindowCapture.Recreated - statRecreated}; {presenter.TakeShowGaps()}");
                        statSince = clock.ElapsedMilliseconds;
                        statXs.Clear(); statYs.Clear(); statSizes.Clear(); statGaps.Clear(); statDuplicates = 0; statRecreated = WindowCapture.Recreated;
                    }
                }
                if (panelPause)
                {
                    lastTime = null; // nothing is generated behind the game; the frame rate starts fresh after
                    continue;
                }
                if (diagUntil > 0)
                {
                    diagFrames++;
                    diagMaxGap = Math.Max(diagMaxGap, clock.ElapsedMilliseconds - diagLastFrame);
                }
                diagLastFrame = clock.ElapsedMilliseconds;
                var (w, h) = source.Size;

                if (lastTime is { } lt)
                {
                    // The game's average frame distance, slowly: single frames come 12 to 50 ms apart in a windowed
                    // game at a steady 40 fps, and the output must not follow that.
                    var dt = (frame.Time - lt).TotalSeconds;
                    if (dt > 0.002 && dt < 0.25) interval = 0.95 * interval + 0.05 * dt;
                }
                lastTime = frame.Time;
                presenter.CountRealFrame(frame.Time);

                var box = new Vortice.Mathematics.Box(frame.X, frame.Y, 0, frame.X + w, frame.Y + h, 1);
                var ownPointer = pointerOn ? pointerPainter.Current(content.Left, content.Top, w, h) : null;
                if (!frameGen)
                {
                    if (plain is null || plain.Width != w || plain.Height != h)
                    {
                        plain?.Dispose();
                        plain = new Img(device, w, h, LsfgPipeline.SourceFormat(hdr), uav: false, rtv: true);
                    }
                    context.CopySubresourceRegion(plain.Texture, 0, 0, 0, 0, frame.Texture, 0, box);
                    if (frame.Pointer is { } p0) presenter.Painter.Pointer(plain.Rtv!, p0);
                    if (ownPointer is not null) presenter.Painter.Pointer(plain.Rtv!, ownPointer);
                    presenter.Show(plain.Srv, w, h, window, capture, (1 / interval, 1 / interval));
                    continue;
                }

                var maxGenerated = adaptive ? MaxAdaptive : fractional ? (int)Math.Ceiling(fraction) : fixedMultiplier - 1;
                if (pipeline is null || pipeline.Width != w || pipeline.Height != h)
                {
                    pipeline?.Dispose();
                    pipeline = new LsfgPipeline(device, context, shaders!, w, h, maxGenerated, flowScale, performance, hdr);
                    lastTime = null;
                    Log.Info($"[frame-gen] {w}x{h}");
                }

                if (adaptive)
                {
                    // Adaptive: as many frames in between as it takes to reach the target frame rate.
                    pipeline.SetGenerated((int)Math.Round(interval * target) - 1);
                }
                else if (fractional)
                {
                    // Fractional (e.g. ×2.5): the frames shown per real frame alternate so that they average the factor.
                    fractionCarry += fraction;
                    var shown = (int)Math.Floor(fractionCarry);
                    fractionCarry -= shown;
                    pipeline.SetGenerated(Math.Max(0, shown - 1));
                }

                context.CopySubresourceRegion(pipeline.NextSource.Texture, 0, 0, 0, 0, frame.Texture, 0, box);
                var newest = pipeline.NextSource;
                if (frame.Pointer is { } p1) presenter.Painter.Pointer(newest.Rtv!, p1);
                if (ownPointer is not null) presenter.Painter.Pointer(newest.Rtv!, ownPointer);
                var ready = pipeline.Process();
                var fps = (1 / interval, (1 / interval) * (pipeline.Generated + 1));

                // Shown on a steady clock, as Lossless Scaling does: every frame (generated or real) one step after
                // the one before, step = the game's average frame distance / frames per real frame. Until 1.4.9 the
                // frames went out as soon as a game frame came in, and in a windowed game they come unevenly
                // (RDR2 at 40 fps: 12 to 50 ms apart), so the shown frames were 0.4 to 41 ms apart instead of a
                // steady 12.5 - the picture twitched. The clock only follows the game slowly: it catches up when it
                // falls more than a step behind; a game frame that comes early waits for its turn (the capture holds one more).
                var now = clock.Elapsed.TotalSeconds;
                var count = ready ? pipeline.Generated + 1 : 1;
                var step = interval / count;
                // Far behind (the first frame, or after a pause): start from now.
                if (showAt < now - interval) showAt = now - step;
                if (showAt > now + 2 * interval) showAt = now + interval;
                // The buffer is held all the time, as in Lossless Scaling: the real frame of this game frame is due two
                // game frames after it was taken (one to wait for the frame the in-between frames lead to, one as the
                // buffer: a game frame up to one frame late still finds its turn ahead). The clock moves a tenth of the way
                // towards that each frame, so single late or early frames do not move it, but it cannot drift away
                // from the game either (until 1.4.14 the buffer was only built after a late frame and ran empty over
                // time when the measured average was a little off; the next late frame left a gap: 34.5 ms).
                var arrival = frame.Time.TotalSeconds - (Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - now);
                var due = arrival + 2 * interval;
                var end = showAt + interval;
                end += 0.1 * (due - end);
                if (end < now + step) end = now + step;
                step = (end - showAt) / count;
                // Queued on the screen's refreshes, when the shown frame rate fits them evenly (40 fps x3 = 120 on
                // 240 Hz: every 2nd refresh): each frame is handed to Windows with "show it N refreshes after the last
                // one", ahead of time, and Windows paces them. PresentMon (20.12.2026, 1.4.16) showed why handing over
                // by our own clock cannot work here: the first in-between frame after Lossless.dll starts on a new game
                // frame needs ~10 ms of GPU time (the game shares the GPU), more than the 8.3 ms until its turn, so it
                // always reached the screen one refresh late and the next one early: 12.5 / 4.2 / 8.3 ms, every game frame.
                var refresh = presenter.MeasuredRefresh;
                var perFrame = refresh > 0 ? refresh * interval / count : 0; // refreshes per shown frame
                // With a margin both ways: the measured game frame rate wobbles a little, and in 1.4.17 that switched
                // between queued and clock-timed hand-over many times a second (PresentMon: seconds that stayed
                // queued showed 93% of the frames exactly 3 refreshes apart, seconds that switched were shaky).
                // Queued starts at a deviation under 0.12 refreshes and only ends above 0.35, or with another count.
                var dev = Math.Abs(perFrame - Math.Round(perFrame));
                var wanted = (uint)Math.Max(1, Math.Round(perFrame));
                bool queued;
                if (presenter.Tearing || perFrame < 0.9) queued = false;
                else if (presenter.SyncOverride == wanted) queued = dev < 0.35;
                else queued = dev < 0.12;
                presenter.SyncOverride = queued ? wanted : null;
                if (queued)
                {
                    for (var i = 0; i < count; i++)
                        presenter.Show(i < count - 1 ? pipeline.Outputs[i].Srv : newest.Srv, w, h, window, capture, fps);
                    showAt = clock.Elapsed.TotalSeconds;
                }
                else
                for (var i = 0; i < count; i++)
                {
                    showAt += step;
                    // Handed over half a refresh before the screen blank nearest to its time, so it is shown at exactly that
                    // blank (handed over by the clock alone, frames landed one blank early or late).
                    var qpcOffset = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - clock.Elapsed.TotalSeconds;
                    WaitUntil(clock, presenter.HandOverFor(showAt + qpcOffset) - qpcOffset);
                    presenter.Show(i < count - 1 ? pipeline.Outputs[i].Srv : newest.Srv, w, h, window, capture, fps);
                }

                if (clock.ElapsedMilliseconds - lastLog > 10000)
                {
                    lastLog = clock.ElapsedMilliseconds;
                    Log.Info($"[frame-gen] {1 / interval:0} fps real, {pipeline.Generated} generated per frame, {w}x{h}");
                }
            }

            pipeline?.Dispose();
            plain?.Dispose();
            try { source.Dispose(); } catch { }
            var why = parentGone ? "Sidebar ended it" : !IsWindow(window) ? "the game window is gone" : "stopped";
            Log.Info($"[frame-gen] stop: {why}");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("[frame-gen] failed", ex);
            return 1;
        }
        finally
        {
            if (resized is { } r && window != IntPtr.Zero && IsWindow(window)) WindowGeometry.Restore(window, r);
            timeEndPeriod(1);
        }
    }

    /// <summary>Auto mode: the factor that fills the output (for the cursor speed).</summary>
    /// <summary>Is the window in front a real window of its own (not a pop-up, tool window or a part of WebView2)?</summary>
    private static bool RealWindowInFront(out string info)
    {
        var hwnd = GetForegroundWindow();
        info = "nothing";
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        var name = "?";
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { }
        GetWindowRect(hwnd, out WinRect r);
        var tool = (GetWindowLongW(hwnd, -20 /* GWL_EXSTYLE */) & 0x80 /* TOOLWINDOW */) != 0;
        var w = r.Right - r.Left; var h = r.Bottom - r.Top;
        info = $"{name} (pid {pid}, {w}x{h}{(tool ? ", tool window" : "")})";
        return IsWindowVisible(hwnd) && !tool && w >= 640 && h >= 360
               && !name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase);
    }

    private static float AutoScale(Presenter presenter, (int Width, int Height) source)
    {
        var mon = presenter.Monitor;
        if (source.Width <= 0 || source.Height <= 0) return 1;
        return (float)Math.Min(mon.Width / (double)source.Width, mon.Height / (double)source.Height);
    }

    /// <summary>The Direct3D 11 device, on the preferred GPU ("Preferred GPU", by its name) or the default one.</summary>
    private static (ID3D11Device, ID3D11DeviceContext) CreateDevice(string gpu)
    {
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0];
        if (!string.IsNullOrEmpty(gpu))
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                using (adapter)
                {
                    if (!string.Equals(adapter.Description1.Description.Trim(), gpu, StringComparison.OrdinalIgnoreCase)) continue;
                    if (D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels, out ID3D11Device d, out ID3D11DeviceContext c).Success)
                    {
                        Log.Info($"[frame-gen] GPU: {gpu}");
                        return (d, c);
                    }
                }
            }
            Log.Error($"[frame-gen] preferred GPU {gpu} not found, using the default one");
        }
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
        return (device, context);
    }

    /// <summary>The GPUs Windows offers (for "Preferred GPU").</summary>
    public static List<string> Gpus()
    {
        var list = new List<string>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
                using (adapter)
                {
                    var d = adapter.Description1;
                    if ((d.Flags & AdapterFlags.Software) != 0) continue;
                    var name = d.Description.Trim();
                    if (!list.Contains(name)) list.Add(name);
                }
        }
        catch (Exception ex) { Log.Error("GPU list", ex); }
        return list;
    }

    /// <summary>Sleeps most of the way, then spins: frame times need better than a millisecond.</summary>
    private static void WaitUntil(Stopwatch clock, double seconds)
    {
        while (true)
        {
            var left = seconds - clock.Elapsed.TotalSeconds;
            if (left <= 0) return;
            if (left > 0.002) Thread.Sleep(1);
            else Thread.SpinWait(50);
        }
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WinRect r);
    [StructLayout(LayoutKind.Sequential)] private struct WinRect { public int Left, Top, Right, Bottom; }
}
