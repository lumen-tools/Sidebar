using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Sidebar;

/// <summary>
/// The task view of Xbox mode sometimes does nothing on A or on a click, while the D-pad still moves in it. Why is not known
/// (issue 3). So whoever has chosen a tile and still sees the view a moment later gets what was chosen: the tile is
/// asked to open by itself, as a program for blind people would do it. No key and no click is made up, so nothing can reach the
/// program that opens. As long as the view works it is gone long before, and nothing here is done at all.
/// </summary>
internal static class StuckTile
{
    private const uint A = 0xC3, RightStick = 0xD7, Last = 0xDA; // VK_GAMEPAD_...: the right stick moves the pointer, not the choice
    private const int WaitMs = 700; // a view that works is gone within 10 ms

    /// <summary>For tests.</summary>
    internal static bool Works { get; set; } = true;

    /// <summary>For tests: how the last choice ended.</summary>
    internal static string Ended { get; private set; } = "";

    /// <summary>
    /// Before the first click: the first question to Windows about what is on the screen takes 0.1 s, longer than a click.
    /// </summary>
    public static void Prepare() => Task.Run(() => { try { TileOf(AutomationElement.RootElement); AutomationElement.RootElement.GetRuntimeId(); AutomationElement.RootElement.FindFirst(TreeScope.Element, new PropertyCondition(AutomationElement.AutomationIdProperty, "CloseButton")); } catch { } });

    private sealed class Choice
    {
        public IntPtr View;
        public bool Click;
        public volatile bool Let;     // the button is up again
        public POINT At;              // of a click, and the tile that was there
        public volatile int[]? Tile;
    }
    private static volatile Choice? _now;
    private static volatile bool _down;

    /// <summary>Every key that goes on to the program in front. On the keyboard hook's thread: nothing here may take long.</summary>
    public static void Key(uint key, bool down)
    {
        if (key == A)
        {
            var again = down && _down;
            _down = down;
            if (again) return;
            // Pressed once more, as nothing happens: it is the same choice, and does not wait anew.
            if (down)
            {
                if (_now is { Click: false }) return;
                var view = InView();
                _now = view == IntPtr.Zero ? null : new Choice { View = view };
            }
            else if (_now is { Click: false, Let: false } choice) { choice.Let = true; Task.Run(() => After(choice)); }
        }
        else if (down && key is < RightStick or > Last) _now = null; // something else is wanted
    }

    /// <summary>Desktop Mode's left click.</summary>
    public static void Click(bool down)
    {
        if (!down) { if (_now is { Click: true, Let: false } let) { let.Let = true; Task.Run(() => After(let)); } return; }
        var view = InView();
        if (view == IntPtr.Zero || !GetCursorPos(out var at)) { _now = null; return; }
        var choice = new Choice { View = view, Click = true, At = at };
        _now = choice;
        // Looked at now: a click that closes a tile puts the next one in its place.
        Task.Run(() => { try { if (TileAt(at) is { } tile && !choice.Let) choice.Tile = tile.GetRuntimeId(); } catch { } });
    }

    private static IntPtr InView()
    {
        var front = Native.GetForegroundWindow();
        return Works && front != IntPtr.Zero && !PadKeys.ForPanel && Native.ClassOf(front) == "ShellUXFrameWindowClass" ? front : IntPtr.Zero;
    }

    private static void After(Choice choice)
    {
        try
        {
            // Gone for a moment is chosen: the same window comes back when the view is opened again.
            for (var from = Environment.TickCount64; Environment.TickCount64 - from < WaitMs; Thread.Sleep(20))
                if (_now != choice || InView() != choice.View) { Ended = "not any more"; return; }
            // Not while A is down: the program that opens would get it.
            for (var i = 0; i < 60 && _down; i++) { Thread.Sleep(30); if (!_down) Thread.Sleep(60); }
            if (_down || !Still(choice)) { Ended = "not any more"; return; }
            var tile = choice.Click ? TileAt(choice.At) : TileOf(AutomationElement.FocusedElement);
            if (tile is null) { Ended = "no tile"; return; }
            if (choice.Click && choice.Tile is null) { Ended = "looked too late"; return; }
            if (choice.Click && !choice.Tile!.SequenceEqual(tile.GetRuntimeId())) { Ended = "another tile"; return; }
            if (_down || !Still(choice)) return;
            _now = null;
            ((InvokePattern)tile.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            Ended = "asked";
            var ms = 0;
            for (; ms < 1500 && Native.GetForegroundWindow() == choice.View; ms += 20) Thread.Sleep(20);
            Log.Info($"[controller] the task view did nothing on {(choice.Click ? "a click" : "A")}: the tile was asked to open, {(ms < 1500 ? $"done after {ms} ms" : "but the view is still there")}");
        }
        catch (Exception ex) { Log.Info("[controller] the task view did nothing, and the tile could not be opened: " + ex.Message); }
        finally { if (_now == choice) _now = null; }
    }

    private static bool Still(Choice choice) => _now == choice && InView() == choice.View && RealPad.InXboxMode && !GameBarWatch.IsOpenNow;

    /// <summary>
    /// By the places of the tiles around the one with the focus: asked what is at a point or in the window, Windows does not name them.
    /// </summary>
    private static AutomationElement? TileAt(POINT at)
    {
        for (var around = AutomationElement.FocusedElement; around is not null; around = TreeWalker.RawViewWalker.GetParent(around))
        {
            foreach (AutomationElement tile in around.FindAll(TreeScope.Subtree, new PropertyCondition(AutomationElement.ClassNameProperty, "ItemSelectorItemContainer")))
            {
                if (!tile.Current.BoundingRectangle.Contains(at.X, at.Y) || CloseOf(tile) is not { } close) continue;
                return close.Current.BoundingRectangle.Contains(at.X, at.Y) ? null : tile; // that button closes the program
            }
            if (around.Current.NativeWindowHandle != 0) return null; // the whole view: beyond it is the desktop with everything
        }
        return null;
    }

    /// <summary>A program's tile, by the button in it that closes the program. The same window shows other lists as well.</summary>
    private static AutomationElement? TileOf(AutomationElement? element) =>
        element is not null && element.Current.ControlType == ControlType.ListItem && element.Current.ClassName == "ItemSelectorItemContainer"
        && CloseOf(element) is not null ? element : null;

    private static AutomationElement? CloseOf(AutomationElement tile) => tile.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "CloseButton"));

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
}