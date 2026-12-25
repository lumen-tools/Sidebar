using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Sidebar;

/// <summary>
/// Lossless Scaling's countdown over the game: a small white number in a square, centred near the top of the screen.
/// It takes neither the focus nor clicks.
/// </summary>
internal sealed class CountdownWindow : Window
{
    private readonly TextBlock _number = new()
    {
        Foreground = Brushes.White,
        FontFamily = new FontFamily("Segoe UI"),
        FontWeight = FontWeights.SemiBold,
        FontSize = 40,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.9 },
    };
    private IntPtr _hwnd;

    public CountdownWindow()
    {
        Title = "Sidebar countdown";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        Topmost = true;
        Left = Top = -32000; // placed by ShowNumber
        Width = Height = 100;
        // The box is sized in the screen's pixels; the square fills it whatever Windows' scaling is. Its background is
        // MangoHud's (020202, half transparent, no round corners), so the number can be read on a bright picture too.
        Content = new Viewbox { Child = new Grid { Width = 64, Height = 64, Background = new SolidColorBrush(Color.FromArgb(128, 2, 2, 2)), Children = { _number } } };
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex = (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT) & ~Native.WS_EX_APPWINDOW;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    /// <summary>Shows the number on the game's screen; null takes it away.</summary>
    public void ShowNumber(int? number, IntPtr game)
    {
        if (number is null) { if (IsVisible) Hide(); return; }
        _number.Text = number.Value.ToString(CultureInfo.InvariantCulture);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(Native.MonitorOf(game), ref info)) return;
        if (!IsVisible) Show();
        var screen = info.rcMonitor;
        int screenHeight = screen.Bottom - screen.Top, height = Math.Max(32, screenHeight * 5 / 100), width = height;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, (screen.Left + screen.Right - width) / 2, screen.Top + screenHeight * 9 / 100,
            width, height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }
}
