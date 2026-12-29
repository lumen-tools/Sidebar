// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Sidebar.FrameGen;

/// <summary>One captured picture of the game: the texture, the part of it that shows the game, and when it was made.</summary>
internal sealed class CapturedFrame(ID3D11Texture2D texture, int x, int y, TimeSpan time, Action release) : IDisposable
{
    public ID3D11Texture2D Texture { get; } = texture;
    public int X { get; } = x;
    public int Y { get; } = y;
    public TimeSpan Time { get; } = time;
    /// <summary>DXGI capture with "Scale cursor": the pointer to draw into the picture (WGC draws it itself).</summary>
    public PointerImage? Pointer { get; init; }
    public void Dispose() { Texture.Dispose(); release(); }
}

/// <summary>Where the game's frames come from: Windows Graphics Capture or DXGI Desktop Duplication.</summary>
internal interface IFrameSource : IDisposable
{
    /// <summary>The size of the game picture (what the pipeline works on).</summary>
    (int Width, int Height) Size { get; }
    event Action? Closed;
    CapturedFrame? Next(int timeoutMs);
}

/// <summary>
/// Windows Graphics Capture of one window: works for every graphics API (DirectX 9–12, Vulkan, OpenGL) because it
/// takes the finished picture from the compositor, never touches the game process and does not include other windows
/// (so an overlay above the game stays out of the generated frames).
/// </summary>
internal sealed class WindowCapture : IFrameSource
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface(ref Guid iid);
    }

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid Texture2DIid = typeof(ID3D11Texture2D).GUID;

    private readonly IDirect3DDevice _winrtDevice;
    private readonly GraphicsCaptureItem _item;
    private Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private readonly AutoResetEvent _arrived = new(false);
    private Windows.Graphics.SizeInt32 _poolSize;
    private readonly IntPtr _window;
    private readonly CaptureOptions _o;
    private readonly DirectXPixelFormat _format;
    private readonly int _buffers;
    private (int Width, int Height) _size;

    public event Action? Closed;

    public WindowCapture(ID3D11Device device, IntPtr window, CaptureOptions options)
    {
        _window = window;
        _o = options;
        _format = options.Hdr ? DirectXPixelFormat.R16G16B16A16Float : DirectXPixelFormat.B8G8R8A8UIntNormalized;
        // One more than the queue: frame generation shows on a steady clock, and a game frame that comes early
        // waits in the capture until its turn; with no room for it, it was dropped (a step left out on screen).
        _buffers = Math.Clamp(options.Queue + 2, 2, 4);
        using var dxgi = device.QueryInterface<Vortice.DXGI.IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var raw));
        _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(raw);
        Marshal.Release(raw);

        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = factory.AsInterface<IGraphicsCaptureItemInterop>();
        var iid = GraphicsCaptureItemIid;
        var itemPtr = interop.CreateForWindow(window, ref iid);
        _item = GraphicsCaptureItem.FromAbi(itemPtr);
        Marshal.Release(itemPtr);
        _item.Closed += (_, _) => Closed?.Invoke();

        _poolSize = _item.Size;
        _size = (_poolSize.Width, _poolSize.Height);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, _format, _buffers, _poolSize);
        _pool.FrameArrived += (_, _) => _arrived.Set();
        _session = _pool.CreateCaptureSession(_item);
        // Scale cursor: the pointer is part of the picture and is scaled with it (as in Lossless Scaling).
        try { _session.IsCursorCaptureEnabled = options.Cursor; } catch { }
        try { _session.IsBorderRequired = false; } catch { } // Windows 11: no yellow border
        _session.StartCapture();
    }

    /// <summary>Asks Windows once for capture without the yellow border (Windows 11; ignored elsewhere).</summary>
    public static void RequestBorderless()
    {
        try { GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask().Wait(2000); } catch { }
    }

    /// <summary>Waits for the next frame of the window; null after the timeout.</summary>
    /// <summary>How often the window's picture changed size (the frame is dropped each time), for the log.</summary>
    public static int Recreated;

    public CapturedFrame? Next(int timeoutMs)
    {
        if (!_arrived.WaitOne(timeoutMs)) return null;
        var frame = _pool.TryGetNextFrame();
        if (frame is null) return null;
        if (_o.Queue == 0)
        {
            // Queue target 0: always the newest frame, older ones are dropped (lowest latency).
            for (var next = _pool.TryGetNextFrame(); next is not null; next = _pool.TryGetNextFrame())
            {
                frame.Dispose();
                frame = next;
            }
        }

        if (frame.ContentSize.Width != _poolSize.Width || frame.ContentSize.Height != _poolSize.Height)
        {
            // The window changed size: the pool follows, and this frame is dropped.
            _poolSize = frame.ContentSize;
            Recreated++;
            frame.Dispose();
            _pool.Recreate(_winrtDevice, _format, _buffers, _poolSize);
            return null;
        }

        var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
        var iid = Texture2DIid;
        var texture = new ID3D11Texture2D(access.GetInterface(ref iid));
        // Only the game content: the picture covers the window's frame, the content is its client area (minus the crop).
        var frameBounds = WindowGeometry.Frame(_window);
        var inside = WindowGeometry.Inside(WindowGeometry.Content(_window, _o), frameBounds.Left, frameBounds.Top, _poolSize.Width, _poolSize.Height);
        _size = (inside.Width, inside.Height);
        return new CapturedFrame(texture, inside.Left, inside.Top, frame.SystemRelativeTime, frame.Dispose);
    }

    public (int Width, int Height) Size => _size;

    public void Dispose()
    {
        try { _session.Dispose(); } catch { }
        try { _pool.Dispose(); } catch { }
    }
}
