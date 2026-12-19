// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sidebar.FrameGen;

/// <summary>
/// DXGI Desktop Duplication of the game's monitor, cut to the game window: the "DXGI" capture of Lossless Scaling.
/// Sidebar's own output window is kept out of it (excluded from capture), so it never captures its own frames.
/// </summary>
internal sealed class DesktopCapture : IFrameSource
{
    private readonly ID3D11Device _device;
    private readonly IntPtr _window;
    private IDXGIOutput1? _output;
    private IDXGIOutputDuplication? _dup;
    private RECT _desktop; // the monitor in desktop coordinates
    private (int Width, int Height) _size;

    public event Action? Closed;

    public DesktopCapture(ID3D11Device device, IntPtr window)
    {
        _device = device;
        _window = window;
        Open();
    }

    public (int Width, int Height) Size => _size;

    private void Open()
    {
        _dup?.Dispose();
        _output?.Dispose();
        _dup = null;
        _output = null;

        var monitor = MonitorFromWindow(_window, 2);
        using var dxgi = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        for (uint i = 0; adapter.EnumOutputs(i, out var output).Success; i++)
        {
            using (output)
            {
                var desc = output.Description;
                if (desc.Monitor != monitor) continue;
                _output = output.QueryInterface<IDXGIOutput1>();
                var r = desc.DesktopCoordinates;
                _desktop = new RECT { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
                break;
            }
        }
        if (_output is null) throw new InvalidOperationException("the game's monitor is not on the graphics card Sidebar uses");
        _dup = _output.DuplicateOutput(_device);
        UpdateSize();
    }

    private RECT Crop()
    {
        if (DwmGetWindowAttribute(_window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(_window, out r);
        return new RECT
        {
            Left = Math.Clamp(r.Left, _desktop.Left, _desktop.Right) - _desktop.Left,
            Top = Math.Clamp(r.Top, _desktop.Top, _desktop.Bottom) - _desktop.Top,
            Right = Math.Clamp(r.Right, _desktop.Left, _desktop.Right) - _desktop.Left,
            Bottom = Math.Clamp(r.Bottom, _desktop.Top, _desktop.Bottom) - _desktop.Top,
        };
    }

    private RECT UpdateSize()
    {
        var c = Crop();
        _size = (Math.Max(1, c.Right - c.Left), Math.Max(1, c.Bottom - c.Top));
        return c;
    }

    public CapturedFrame? Next(int timeoutMs)
    {
        if (!IsWindow(_window)) { Closed?.Invoke(); return null; }
        if (_dup is null) { try { Open(); } catch { Thread.Sleep(200); return null; } }

        var result = _dup!.AcquireNextFrame((uint)timeoutMs, out var info, out var resource);
        if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code) return null;
        if (result.Code == Vortice.DXGI.ResultCode.AccessLost.Code)
        {
            // Display mode or fullscreen change: start again.
            _dup.Dispose();
            _dup = null;
            return null;
        }
        result.CheckError();

        var dup = _dup;
        if (info.LastPresentTime == 0)
        {
            // Only the mouse pointer moved: no new picture.
            resource.Dispose();
            dup.ReleaseFrame();
            return null;
        }

        var texture = resource.QueryInterface<ID3D11Texture2D>();
        resource.Dispose();
        var crop = UpdateSize();
        var time = TimeSpan.FromSeconds(info.LastPresentTime / (double)Stopwatch.Frequency);
        return new CapturedFrame(texture, crop.Left, crop.Top, time, () => { try { dup.ReleaseFrame(); } catch { } });
    }

    public void Dispose()
    {
        _dup?.Dispose();
        _output?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
}
