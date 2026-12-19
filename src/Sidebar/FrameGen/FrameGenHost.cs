// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace Sidebar.FrameGen;

/// <summary>
/// Sidebar's frame generation, run as its own process: Sidebar.exe --framegen &lt;window&gt; &lt;multiplier&gt; &lt;Lossless.dll&gt; &lt;flow scale&gt; &lt;quality|performance&gt;.
/// For every new frame of the game window it runs LSFG 3.1 and shows the generated frames, then the real one,
/// spread over the time between two real frames (one frame of delay, like Lossless Scaling).
/// It ends when the game window closes, when Sidebar closes its input, or when Sidebar ends it.
/// </summary>
internal static class FrameGenHost
{
    public static int Run(string[] args)
    {
        try
        {
            var window = new IntPtr(long.Parse(args[1]));
            var multiplier = Math.Clamp(int.Parse(args[2]), 2, 4);
            var dll = args[3];
            var flowScale = args.Length > 4 ? float.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 1f;
            var performance = args.Length > 5 && args[5] == "performance";
            Log.Info($"[frame-gen] start: x{multiplier}, flow {flowScale}, {(performance ? "performance" : "quality")}, window 0x{window:X}");

            timeBeginPeriod(1);
            var shaders = LsfgShaders.Load(dll, performance);

            D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 }, out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
            using var _ = device;
            using var __ = context;

            WindowCapture.RequestBorderless();
            using var capture = new WindowCapture(device, window);
            var closed = false;
            capture.Closed += () => closed = true;
            using var presenter = new Presenter(device, window);

            // Sidebar keeps our standard input open; when Sidebar ends, it closes and frame generation stops.
            var parentGone = false;
            new Thread(() => { try { Console.In.ReadToEnd(); } catch { } parentGone = true; }) { IsBackground = true }.Start();

            LsfgPipeline? pipeline = null;
            TimeSpan? lastTime = null;
            double interval = 1.0 / 60; // seconds between real frames, smoothed
            var clock = Stopwatch.StartNew();
            var lastTrack = 0L;

            while (!closed && !parentGone && IsWindow(window))
            {
                Presenter.Pump();
                if (clock.ElapsedMilliseconds - lastTrack > 500)
                {
                    lastTrack = clock.ElapsedMilliseconds;
                    presenter.Track(window);
                    presenter.KeepBelowOverlay();
                }

                var next = capture.Next(50);
                if (next is null) continue;
                var (texture, time, frame) = next.Value;
                try
                {
                    var (w, h) = capture.Size;
                    if (pipeline is null || pipeline.Width != w || pipeline.Height != h)
                    {
                        pipeline?.Dispose();
                        pipeline = new LsfgPipeline(device, context, shaders, w, h, multiplier - 1, flowScale, performance);
                        lastTime = null;
                        Log.Info($"[frame-gen] {w}x{h}");
                    }

                    context.CopyResource(pipeline.NextSource.Texture, texture);
                    var newest = pipeline.NextSource;
                    var ready = pipeline.Process();

                    if (lastTime is { } lt)
                    {
                        var dt = (time - lt).TotalSeconds;
                        if (dt > 0.002 && dt < 0.25) interval = 0.8 * interval + 0.2 * dt;
                    }
                    lastTime = time;

                    var start = clock.Elapsed.TotalSeconds;
                    if (ready)
                    {
                        var step = interval / multiplier;
                        for (var i = 0; i < pipeline.Generated; i++)
                        {
                            WaitUntil(clock, start + i * step);
                            presenter.Show(pipeline.Outputs[i].Srv, window);
                        }
                        WaitUntil(clock, start + pipeline.Generated * step);
                    }
                    presenter.Show(newest.Srv, window);
                }
                finally
                {
                    texture.Dispose();
                    frame.Dispose();
                }
            }

            pipeline?.Dispose();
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
