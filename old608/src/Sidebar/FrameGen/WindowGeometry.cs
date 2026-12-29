// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;

namespace Sidebar.FrameGen;

/// <summary>What to capture of the game window: the settings of Lossless Scaling's capture.</summary>
internal sealed record CaptureOptions(
    bool Cursor,                                   // scale cursor: the pointer is part of the captured picture
    int Queue,                                     // queue target 0–2: frames kept ready
    bool Hdr,                                      // 16-bit float capture for HDR
    int CropLeft, int CropTop, int CropRight, int CropBottom); // crop input, pixels from each edge

/// <summary>
/// Where the game's picture is: like Lossless Scaling, only the content of the window (its client area), without the
/// title bar and borders, minus what "Crop input" takes away.
/// </summary>
internal static class WindowGeometry
{
    public readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Math.Max(0, Right - Left);
        public int Height => Math.Max(0, Bottom - Top);
    }

    /// <summary>The window's visible bounds (without the invisible resize border): what Windows Graphics Capture returns.</summary>
    public static Rect Frame(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(window, out r);
        return new Rect(r.Left, r.Top, r.Right, r.Bottom);
    }

    /// <summary>The game content on screen: the client area, minus the crop.</summary>
    public static Rect Content(IntPtr window, CaptureOptions o)
    {
        GetClientRect(window, out var c);
        var p = new POINT();
        ClientToScreen(window, ref p);
        var left = p.X + Math.Max(0, o.CropLeft);
        var top = p.Y + Math.Max(0, o.CropTop);
        var right = p.X + c.Right - Math.Max(0, o.CropRight);
        var bottom = p.Y + c.Bottom - Math.Max(0, o.CropBottom);
        if (right <= left || bottom <= top) return new Rect(p.X, p.Y, p.X + c.Right, p.Y + c.Bottom); // crop larger than the window: ignored
        return new Rect(left, top, right, bottom);
    }

    /// <summary>The content inside a picture of <paramref name="size"/> that starts at <paramref name="origin"/> on screen.</summary>
    public static Rect Inside(Rect content, int originX, int originY, int width, int height)
    {
        var l = Math.Clamp(content.Left - originX, 0, width);
        var t = Math.Clamp(content.Top - originY, 0, height);
        var r = Math.Clamp(content.Right - originX, l, width);
        var b = Math.Clamp(content.Bottom - originY, t, height);
        if (r - l < 8 || b - t < 8) return new Rect(0, 0, width, height); // minimised or off screen: the whole picture
        return new Rect(l, t, r, b);
    }

    /// <summary>Resizes the window so that its client area is <paramref name="w"/> × <paramref name="h"/>, at the top left of its monitor.</summary>
    /// <summary>The game window as it was before "Resize before scaling", to put it back.</summary>
    public sealed record Saved(Rect Bounds, long Style, long ExStyle);

    /// <summary>
    /// Resize before scaling: the game's picture (client area) gets exactly <paramref name="w"/> x <paramref name="h"/>
    /// at the monitor's top left corner. Borderless (no scaling, as in Lossless Scaling): the title bar and frame are
    /// taken off, so the picture fills the screen; before, the whole window went to the corner and the picture sat a
    /// title bar lower and ran off the bottom.
    /// </summary>
    public static Saved ResizeClient(IntPtr window, int monitorLeft, int monitorTop, int w, int h, bool borderless)
    {
        GetWindowRect(window, out var before);
        var style = GetWindowLongPtrW(window, -16 /* GWL_STYLE */).ToInt64();
        var exStyle = GetWindowLongPtrW(window, -20 /* GWL_EXSTYLE */).ToInt64();
        var saved = new Saved(new Rect(before.Left, before.Top, before.Right, before.Bottom), style, exStyle);

        var newStyle = style;
        var newEx = exStyle;
        if (borderless)
        {
            newStyle &= ~(0x00C00000L /* CAPTION */ | 0x00040000L /* THICKFRAME */ | 0x00080000L /* SYSMENU */ |
                          0x00020000L /* MINIMIZEBOX */ | 0x00010000L /* MAXIMIZEBOX */ | 0x00800000L /* BORDER */);
            newEx &= ~(0x00000001L /* DLGMODALFRAME */ | 0x00000200L /* CLIENTEDGE */ | 0x00020000L /* STATICEDGE */ | 0x00000100L /* WINDOWEDGE */);
            SetWindowLongPtrW(window, -16, new IntPtr(newStyle));
            SetWindowLongPtrW(window, -20, new IntPtr(newEx));
        }
        var r = new RECT { Left = 0, Top = 0, Right = w, Bottom = h };
        AdjustWindowRectExForDpi(ref r, (uint)newStyle, false, (uint)newEx, GetDpiForWindow(window));
        // r.Left / r.Top are the frame's size (negative): the window starts that far before the corner.
        SetWindowPos(window, IntPtr.Zero, monitorLeft + r.Left, monitorTop + r.Top, r.Right - r.Left, r.Bottom - r.Top,
            0x0004 | 0x0010 | 0x0020 /* NOZORDER | NOACTIVATE | FRAMECHANGED */);
        return saved;
    }

    public static void Restore(IntPtr window, Saved saved)
    {
        SetWindowLongPtrW(window, -16, new IntPtr(saved.Style));
        SetWindowLongPtrW(window, -20, new IntPtr(saved.ExStyle));
        var r = saved.Bounds;
        SetWindowPos(window, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, 0x0004 | 0x0010 | 0x0020);
    }

    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern bool AdjustWindowRectExForDpi(ref RECT r, uint style, bool menu, uint exStyle, uint dpi);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
}
