using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Windows' on-screen keyboard: where it is on the screen. It lies above normal windows, but below those of a program with
/// uiAccess: Sidebar's panel would cover its keys, so the panel ends above it (PanelWindow), and the file dialogs are not
/// shown by Sidebar itself (FileDialogs).
/// </summary>
internal static class TouchKeyboard
{
    /// <summary>Null: it is not out. In pixels of the screen.</summary>
    public static Native.RECT? Shown()
    {
        try
        {
            _pane ??= (IFrameworkInputPane)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72"))!)!;
            return _pane.Location(out var r) == 0 && r.Bottom - r.Top > 50 && r.Right - r.Left > 50 ? r : null;
        }
        catch (Exception ex) { Log.Once("touch-keyboard", "[keyboard] Windows does not tell of the on-screen keyboard: " + ex.Message); return null; }
    }

    [ThreadStatic] private static IFrameworkInputPane? _pane;

    [ComImport, Guid("5752238B-24F0-495A-82F1-2FD593056796"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFrameworkInputPane
    {
        [PreserveSig] int Advise(IntPtr window, IntPtr handler, out int cookie);
        [PreserveSig] int AdviseWithHWND(IntPtr window, IntPtr handler, out int cookie);
        [PreserveSig] int Unadvise(int cookie);
        [PreserveSig] int Location(out Native.RECT screen);
    }
}
