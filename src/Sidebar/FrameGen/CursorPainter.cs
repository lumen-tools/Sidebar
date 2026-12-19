// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sidebar.FrameGen;

/// <summary>
/// "Scale cursor" together with "Hide cursor", as in Lossless Scaling: the real pointer is hidden, and Sidebar draws
/// the pointer itself into the game picture, so it is scaled with it and sits exactly where the click will land.
/// The pointer's look is read from Windows each frame (arrow, hand, text beam, a game's own pointer ...); for the
/// standard pointers that Sidebar has hidden, the copy of the original kept by <see cref="CursorControl"/> is used.
/// </summary>
internal sealed class CursorPainter : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly Func<IntPtr, IntPtr> _original;
    private readonly Dictionary<IntPtr, Shape?> _cache = new();

    private sealed record Shape(ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv, int Width, int Height, int HotX, int HotY) : IDisposable
    {
        public void Dispose() { Srv.Dispose(); Texture.Dispose(); }
    }

    public CursorPainter(ID3D11Device device, Func<IntPtr, IntPtr> original)
    {
        _device = device;
        _original = original;
    }

    /// <summary>The pointer for a frame whose top left corner is at <paramref name="contentLeft"/>, <paramref name="contentTop"/> on the screen, or null.</summary>
    public PointerImage? Current(int contentLeft, int contentTop, int width, int height)
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info) || (info.flags & 1 /* CURSOR_SHOWING */) == 0 || info.hCursor == IntPtr.Zero) return null;
        var x = info.ptScreenPos.X - contentLeft;
        var y = info.ptScreenPos.Y - contentTop;
        if (x < 0 || y < 0 || x >= width || y >= height) return null;

        var handle = _original(info.hCursor);
        if (!_cache.TryGetValue(handle, out var shape))
        {
            shape = Read(handle);
            _cache[handle] = shape;
        }
        return shape is null ? null : new PointerImage(shape.Srv, x - shape.HotX, y - shape.HotY, shape.Width, shape.Height);
    }

    private Shape? Read(IntPtr cursor)
    {
        if (!GetIconInfo(cursor, out var ii)) return null;
        try
        {
            var mono = ii.hbmColor == IntPtr.Zero;
            var maskBits = Bits(ii.hbmMask, out var mw, out var mh);
            if (maskBits is null) return null;
            int w = mw, h = mono ? mh / 2 : mh;
            var bgra = new byte[w * h * 4];

            if (!mono)
            {
                var color = Bits(ii.hbmColor, out var cw, out var ch);
                if (color is null || cw != w || ch != h) return null;
                Buffer.BlockCopy(color, 0, bgra, 0, bgra.Length);
                var anyAlpha = false;
                for (var i = 3; i < bgra.Length; i += 4) if (bgra[i] != 0) { anyAlpha = true; break; }
                if (!anyAlpha)
                    for (var i = 0; i < w * h; i++) bgra[i * 4 + 3] = maskBits[i * 4] == 0 ? (byte)255 : (byte)0; // AND mask: 0 = drawn
            }
            else
            {
                // Monochrome: AND mask on top, XOR mask below. "Invert" pixels are drawn black (as on most backgrounds).
                for (var y = 0; y < h; y++)
                    for (var x = 0; x < w; x++)
                    {
                        var and = maskBits[(y * w + x) * 4] != 0;
                        var xor = maskBits[((y + h) * w + x) * 4] != 0;
                        var o = (y * w + x) * 4;
                        if (and && !xor) continue; // transparent
                        var white = !and && xor;
                        bgra[o] = bgra[o + 1] = bgra[o + 2] = white ? (byte)255 : (byte)0;
                        bgra[o + 3] = 255;
                    }
            }

            var data = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                var texture = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
                }, new SubresourceData(data.AddrOfPinnedObject(), (uint)(w * 4)));
                return new Shape(texture, _device.CreateShaderResourceView(texture), w, h, (int)ii.xHotspot, (int)ii.yHotspot);
            }
            finally { data.Free(); }
        }
        catch (Exception ex)
        {
            Log.Error("[frame-gen] pointer could not be read", ex);
            return null;
        }
        finally
        {
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
        }
    }

    /// <summary>A bitmap's pixels as 32-bit BGRA, top row first.</summary>
    private static byte[]? Bits(IntPtr bitmap, out int width, out int height)
    {
        width = height = 0;
        if (GetObjectW(bitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0) return null;
        width = bm.bmWidth;
        height = bm.bmHeight;
        var bmi = new BITMAPINFOHEADER
        {
            biSize = 40, biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32,
        };
        var bits = new byte[width * height * 4];
        var dc = GetDC(IntPtr.Zero);
        try { return GetDIBits(dc, bitmap, 0, (uint)height, bits, ref bmi, 0) == 0 ? null : bits; }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    public void Dispose()
    {
        foreach (var s in _cache.Values) s?.Dispose();
        _cache.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }
    [StructLayout(LayoutKind.Sequential)] private struct ICONINFO { public bool fIcon; public uint xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public uint[] colors;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(IntPtr obj, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFOHEADER info, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
}
