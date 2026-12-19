// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sidebar.FrameGen;

/// <summary>The mouse pointer to draw into a captured picture (DXGI capture delivers it separately).</summary>
internal sealed record PointerImage(ID3D11ShaderResourceView Srv, int X, int Y, int Width, int Height);

/// <summary>
/// DXGI Desktop Duplication of the game's monitor, cut to the game content: the "DXGI" capture of Lossless Scaling.
/// Sidebar's own output window is kept out of it (excluded from capture), so it never captures its own frames.
/// With "Scale cursor" the pointer is drawn into the picture, as Windows Graphics Capture does by itself.
/// </summary>
internal sealed class DesktopCapture : IFrameSource
{
    private readonly ID3D11Device _device;
    private readonly IntPtr _window;
    private readonly CaptureOptions _o;
    private IDXGIOutput1? _output;
    private IDXGIOutputDuplication? _dup;
    private WindowGeometry.Rect _desktop; // the monitor in desktop coordinates
    private (int Width, int Height) _size;

    // Pointer: its shape (kept until Windows sends a new one) and where it is.
    private ID3D11Texture2D? _pointerTexture;
    private ID3D11ShaderResourceView? _pointerSrv;
    private int _pointerW, _pointerH, _pointerX, _pointerY;
    private bool _pointerVisible;

    public event Action? Closed;

    public DesktopCapture(ID3D11Device device, IntPtr window, CaptureOptions options)
    {
        _device = device;
        _window = window;
        _o = options;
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
                _desktop = new WindowGeometry.Rect(r.Left, r.Top, r.Right, r.Bottom);
                break;
            }
        }
        if (_output is null) throw new InvalidOperationException("the game's monitor is not on the graphics card Sidebar uses (choose it under Preferred GPU)");

        if (_o.Hdr)
        {
            // HDR: the desktop in 16-bit float (Windows 10 1803 and later).
            using var o5 = _output.QueryInterfaceOrNull<IDXGIOutput5>();
            if (o5 is not null)
            {
                _dup = o5.DuplicateOutput1(_device, [Format.R16G16B16A16_Float]);
                Crop();
                return;
            }
        }
        _dup = _output.DuplicateOutput(_device);
        Crop();
    }

    private WindowGeometry.Rect Crop()
    {
        var inside = WindowGeometry.Inside(WindowGeometry.Content(_window, _o), _desktop.Left, _desktop.Top, _desktop.Width, _desktop.Height);
        _size = (inside.Width, inside.Height);
        return inside;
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

        if (_o.Cursor) UpdatePointer(dup, info);

        if (info.LastPresentTime == 0)
        {
            // Only the mouse pointer moved: no new picture.
            resource.Dispose();
            dup.ReleaseFrame();
            return null;
        }

        var texture = resource.QueryInterface<ID3D11Texture2D>();
        resource.Dispose();
        var crop = Crop();
        var time = TimeSpan.FromSeconds(info.LastPresentTime / (double)Stopwatch.Frequency);
        PointerImage? pointer = null;
        if (_o.Cursor && _pointerVisible && _pointerSrv is not null)
            pointer = new PointerImage(_pointerSrv, _pointerX - crop.Left, _pointerY - crop.Top, _pointerW, _pointerH);
        return new CapturedFrame(texture, crop.Left, crop.Top, time, () => { try { dup.ReleaseFrame(); } catch { } }) { Pointer = pointer };
    }

    /// <summary>Keeps the pointer's position and, when Windows sends one, its new shape as a BGRA texture.</summary>
    private void UpdatePointer(IDXGIOutputDuplication dup, OutduplFrameInfo info)
    {
        if (info.LastMouseUpdateTime != 0)
        {
            _pointerVisible = info.PointerPosition.Visible;
            _pointerX = info.PointerPosition.Position.X;
            _pointerY = info.PointerPosition.Position.Y;
        }
        if (info.PointerShapeBufferSize == 0) return;

        var buffer = new byte[info.PointerShapeBufferSize];
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            dup.GetFramePointerShape(info.PointerShapeBufferSize, handle.AddrOfPinnedObject(), out _, out var shape).CheckError();
            var w = (int)shape.Width;
            var h = shape.Type == 1 ? (int)shape.Height / 2 : (int)shape.Height; // monochrome: AND mask above XOR mask
            var pitch = (int)shape.Pitch;
            var bgra = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    var o = (y * w + x) * 4;
                    switch (shape.Type)
                    {
                        case 1: // monochrome
                        {
                            var bit = 0x80 >> (x % 8);
                            var and = (buffer[y * pitch + x / 8] & bit) != 0;
                            var xor = (buffer[(y + h) * pitch + x / 8] & bit) != 0;
                            byte c = xor ? (byte)255 : (byte)0;
                            bgra[o] = bgra[o + 1] = bgra[o + 2] = c;
                            bgra[o + 3] = and && !xor ? (byte)0 : (byte)255;
                            break;
                        }
                        case 2: // colour, with alpha
                            Array.Copy(buffer, y * pitch + x * 4, bgra, o, 4);
                            break;
                        default: // masked colour: alpha 0xFF means XOR with the screen, drawn as the colour itself
                            Array.Copy(buffer, y * pitch + x * 4, bgra, o, 3);
                            var mask = buffer[y * pitch + x * 4 + 3];
                            bgra[o + 3] = mask == 0 ? (byte)255 : (bgra[o] | bgra[o + 1] | bgra[o + 2]) == 0 ? (byte)0 : (byte)255;
                            break;
                    }
                }
            _pointerSrv?.Dispose();
            _pointerTexture?.Dispose();
            var data = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                _pointerTexture = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)Math.Max(1, w), Height = (uint)Math.Max(1, h), MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
                }, new SubresourceData(data.AddrOfPinnedObject(), (uint)(w * 4)));
            }
            finally { data.Free(); }
            _pointerSrv = _device.CreateShaderResourceView(_pointerTexture);
            _pointerW = w;
            _pointerH = h;
            // The hot spot is where the pointer points: the picture starts that far up and left.
            _pointerX -= (int)shape.HotSpot.X;
            _pointerY -= (int)shape.HotSpot.Y;
        }
        catch (Exception ex) { Log.Error("[frame-gen] pointer shape", ex); }
        finally { handle.Free(); }
    }

    public void Dispose()
    {
        _pointerSrv?.Dispose();
        _pointerTexture?.Dispose();
        _dup?.Dispose();
        _output?.Dispose();
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
}
