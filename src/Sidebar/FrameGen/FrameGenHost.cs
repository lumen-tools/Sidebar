// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Sidebar.FrameGen;

/// <summary>
/// Sidebar's Lossless Scaling engine, run as its own process: Sidebar.exe --framegen key=value …
/// (window, dll, fg = off|2|3|4|adaptive, target, flow, model = quality|performance, capture = wgc|dxgi,
/// sync = vsync|off, latency, scaling, sharpness, fit, ls1 = quality|performance).
/// It captures the game window, generates frames with LSFG 3.1 (if on), scales (if on) and shows the result in its
/// own window above the game. Generated frames and the real one are spread over the time between two real frames
/// (one frame of delay, like Lossless Scaling). It ends when the game window closes, or when Sidebar closes its input.
/// </summary>
internal static class FrameGenHost
{
    private const int MaxAdaptive = 7; // up to 8× in adaptive mode

    public static int Run(string[] args)
    {
        var a = args.Skip(1).Select(x => x.Split('=', 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
        string Get(string key, string fallback) => a.TryGetValue(key, out var v) ? v : fallback;
        float F(string key, float fallback) => float.TryParse(Get(key, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

        try
        {
            var window = new IntPtr(long.Parse(Get("window", "0")));
            var dll = Get("dll", "");
            var fg = Get("fg", "off");
            var adaptive = fg == "adaptive";
            var fixedMultiplier = int.TryParse(fg, out var m) ? Math.Clamp(m, 2, 4) : 0;
            var frameGen = adaptive || fixedMultiplier > 0;
            var flowScale = Math.Clamp(F("flow", 1f), 0.25f, 1f);
            var performance = Get("model", "quality") == "performance";
            var capture = Get("capture", "wgc");
            var target = Math.Max(30f, F("target", Presenter.RefreshRate(window)));
            var options = new PresentOptions(
                Sync: Get("sync", "vsync"),
                MaxLatency: (int)F("latency", 1),
                Scaling: Get("scaling", "none"),
                Sharpness: Math.Clamp(F("sharpness", 0.5f), 0f, 1f),
                Fit: Get("fit", "fit"),
                ExcludeFromCapture: capture == "dxgi",
                LosslessDll: dll.Length > 0 ? dll : null,
                Ls1Performance: Get("ls1", "quality") == "performance");
            Log.Info($"[frame-gen] start: fg {fg}{(adaptive ? $" → {target} fps" : "")}, flow {flowScale}, {(performance ? "performance" : "quality")}, " +
                     $"capture {capture}, sync {options.Sync}, latency {options.MaxLatency}, scaling {options.Scaling} ({options.Sharpness:0.##}, {options.Fit})");

            timeBeginPeriod(1);
            var shaders = frameGen ? LsfgShaders.Load(dll, performance) : null;

            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
            using var _ = device;
            using var __ = context;

            IFrameSource source;
            if (capture == "dxgi") source = new DesktopCapture(device, window);
            else
            {
                WindowCapture.RequestBorderless();
                source = new WindowCapture(device, window);
            }
            using var ___ = source;
            var closed = false;
            source.Closed += () => closed = true;
            using var presenter = new Presenter(device, window, options);
            Log.Info($"[frame-gen] output: {presenter.Description}");

            // Sidebar keeps our standard input open; when Sidebar ends, it closes and the engine stops.
            var parentGone = false;
            new Thread(() => { try { Console.In.ReadToEnd(); } catch { } parentGone = true; }) { IsBackground = true }.Start();

            LsfgPipeline? pipeline = null;
            Img? plain = null; // the captured frame, without frame generation
            TimeSpan? lastTime = null;
            double interval = 1.0 / 60; // seconds between real frames, smoothed
            var clock = Stopwatch.StartNew();
            var lastTrack = 0L;
            var lastLog = 0L;

            while (!closed && !parentGone && IsWindow(window))
            {
                Presenter.Pump();
                if (clock.ElapsedMilliseconds - lastTrack > 500)
                {
                    lastTrack = clock.ElapsedMilliseconds;
                    presenter.Track(window);
                    presenter.KeepBelowOverlay();
                }

                using var frame = source.Next(50);
                if (frame is null) continue;
                var (w, h) = source.Size;

                if (lastTime is { } lt)
                {
                    var dt = (frame.Time - lt).TotalSeconds;
                    if (dt > 0.002 && dt < 0.25) interval = 0.8 * interval + 0.2 * dt;
                }
                lastTime = frame.Time;

                var box = new Vortice.Mathematics.Box(frame.X, frame.Y, 0, frame.X + w, frame.Y + h, 1);
                if (!frameGen)
                {
                    if (plain is null || plain.Width != w || plain.Height != h)
                    {
                        plain?.Dispose();
                        plain = new Img(device, w, h, Vortice.DXGI.Format.B8G8R8A8_UNorm, uav: false);
                    }
                    context.CopySubresourceRegion(plain.Texture, 0, 0, 0, 0, frame.Texture, 0, box);
                    presenter.Show(plain.Srv, w, h, window);
                    continue;
                }

                if (pipeline is null || pipeline.Width != w || pipeline.Height != h)
                {
                    pipeline?.Dispose();
                    pipeline = new LsfgPipeline(device, context, shaders!, w, h, adaptive ? MaxAdaptive : fixedMultiplier - 1, flowScale, performance);
                    lastTime = null;
                    Log.Info($"[frame-gen] {w}x{h}");
                }

                // Adaptive: as many frames in between as it takes to reach the target frame rate.
                if (adaptive) pipeline.SetGenerated((int)Math.Round(interval * target) - 1);

                context.CopySubresourceRegion(pipeline.NextSource.Texture, 0, 0, 0, 0, frame.Texture, 0, box);
                var newest = pipeline.NextSource;
                var ready = pipeline.Process();

                var start = clock.Elapsed.TotalSeconds;
                if (ready)
                {
                    var step = interval / (pipeline.Generated + 1);
                    for (var i = 0; i < pipeline.Generated; i++)
                    {
                        WaitUntil(clock, start + i * step);
                        presenter.Show(pipeline.Outputs[i].Srv, w, h, window);
                    }
                    WaitUntil(clock, start + pipeline.Generated * step);
                }
                presenter.Show(newest.Srv, w, h, window);

                if (clock.ElapsedMilliseconds - lastLog > 10000)
                {
                    lastLog = clock.ElapsedMilliseconds;
                    Log.Info($"[frame-gen] {1 / interval:0} fps real, {pipeline.Generated} generated per frame");
                }
            }

            pipeline?.Dispose();
            plain?.Dispose();
            Log.Info("[frame-gen] stop");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("[frame-gen] failed", ex);
            return 1;
        }
        finally
        {
            timeEndPeriod(1);
        }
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
}
