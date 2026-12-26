using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Sidebar;

/// <summary>
/// The mouse pointer while the panel lies over a full screen game that keeps the focus: the game may have hidden Windows'
/// own, or hold it in place. A small window of its own, so it can also leave the panel (a click there closes it).
/// </summary>
internal sealed class PointerWindow : Window
{
    private IntPtr _hwnd;

    public PointerWindow(bool excludedFromCapture)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        (Width, Height) = (18, 26);
        (Left, Top) = (-32000, -32000);
        Content = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M1,1 V18.5 L5.2,14.6 L7.9,21 L10.9,19.7 L8.2,13.5 H14 Z"),
            Fill = Brushes.White, Stroke = Brushes.Black, StrokeThickness = 1.2,
        };
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr((ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW));
            if (excludedFromCapture) Native.SetWindowDisplayAffinity(_hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        };
    }

    /// <summary>To a place on the screen, in pixels, above the panel.</summary>
    public void MoveTo(int x, int y) =>
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
}
