namespace Sidebar;

/// <summary>
/// Windows steers its own apps, the task view and its questions with a controller by turning every press into a key
/// (VK_GAMEPAD_...) for the window with the focus. It does that with the real controller, whatever Sidebar does. While the
/// controller is Sidebar's (the panel is out, or it is the mouse), these keys are stopped here: Sidebar reads it itself.
/// </summary>
internal static class PadKeys
{
    private const uint First = 0xC3, Last = 0xDA;

    /// <summary>The controller is Sidebar's at the moment.</summary>
    public static volatile bool Quiet;

    /// <summary>The panel lies over the task view, which keeps the focus: what would steer the view goes to the panel.</summary>
    public static volatile bool ForPanel;
    /// <summary>up, down, left, right, a, b: from the keyboard, while it is for the panel.</summary>
    public static event Action<string>? Pressed;

    /// <summary>True: the key does not go on. A release always does, or a key held since before would stay down.</summary>
    public static bool Takes(uint key, bool down)
    {
        if (key is >= First and <= Last) return down && (Quiet || ForPanel);
        if (!ForPanel) return false;
        var to = key switch { 0x26 => "up", 0x28 => "down", 0x25 => "left", 0x27 => "right", 0x0D => "a", 0x1B or 0x08 => "b", _ => null };
        if (to is null) return false;
        if (down) ThreadPool.QueueUserWorkItem(_ => Pressed?.Invoke(to));
        return true;
    }
}
