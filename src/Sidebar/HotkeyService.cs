using System.Windows.Interop;

namespace Sidebar;

/// <summary>Registers one system-wide keyboard shortcut (Ctrl+Alt+P for now) through a hidden message window.</summary>
public sealed class HotkeyService : IDisposable
{
    private const int HotkeyId = 0x5150;
    private const uint VK_P = 0x50;
    private readonly HwndSource _source;

    public event Action? Pressed;
    public string Description => "Ctrl + Alt + P";

    public HotkeyService()
    {
        _source = new HwndSource(new HwndSourceParameters("Sidebar.Hotkey") { ParentWindow = new IntPtr(-3) }); // HWND_MESSAGE
        _source.AddHook(WndProc);
        if (!Native.RegisterHotKey(_source.Handle, HotkeyId, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, VK_P))
            Log.Error($"Shortcut {Description} could not be registered, another program may use it");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Pressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Native.UnregisterHotKey(_source.Handle, HotkeyId);
        _source.Dispose();
    }
}
