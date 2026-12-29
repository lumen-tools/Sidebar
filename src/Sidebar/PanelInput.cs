using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;

namespace Sidebar;

/// <summary>
/// Gives the panel's page the mouse and the keyboard that InputGuard fetched while the game keeps the focus. The page gets
/// real mouse and key events (through the browser's own input interface), so everything works as with the focus. A click
/// beside the panel closes it, and does not reach the game either.
/// </summary>
internal sealed class PanelInput : IDisposable
{
    private readonly WebView2 _web;
    private readonly Dispatcher _dispatcher;
    private readonly InputGuard _guard;
    private readonly PointerWindow _pointer;
    private readonly int _left, _top, _width, _screenLeft;
    private volatile int _height;
    /// <summary>The panel ends higher up while the on-screen keyboard is out.</summary>
    public int Height { set => _height = value; }
    private readonly double _scale; // pixels per CSS pixel
    private readonly object _gate = new();
    private int _x, _y;
    private bool _used;
    /// <summary>The mouse was moved for the first time since the panel opened.</summary>
    public Action? MouseUsed { get; set; }
    private bool _moving; // a movement is on its way to the page already
    private int _buttons;
    private volatile bool _ended;

    public PanelInput(WebView2 web, IntPtr game, int left, int top, int width, int height, int screenLeft, double scale, bool excludedFromCapture, Func<uint, bool> leaveToOthers, Action lost, Action beside)
    {
        (_web, _dispatcher, _scale) = (web, web.Dispatcher, scale);
        (_left, _top, _width, _height, _screenLeft) = (left, top, width, height, screenLeft);
        (_x, _y) = (width / 2, height / 3);
        Call("Emulation.setFocusEmulationEnabled", new { enabled = true });
        _pointer = new PointerWindow(excludedFromCapture);
        _guard = new InputGuard(game, leaveToOthers);
        _guard.Moved += (dx, dy) => Move(_x + dx, _y + dy);
        _guard.Placed += (x, y) => Move(x - left, y - top);
        _guard.Button += (button, down) => 
        {
            var (x, y) = At();
            if (down && x < 0) _dispatcher.BeginInvoke(() => { if (!_ended) beside(); });
            else Post(() => Press(button, down, x, y));
        };
        _guard.Wheel += amount => { var (x, y) = At(); if (x >= 0) Post(() => Call("Input.dispatchMouseEvent", new { type = "mouseWheel", x, y, deltaX = 0, deltaY = -amount })); };
        _guard.Key += key => { if (key.Down) _dispatcher.BeginInvoke(HidePointer); var text = key.Down ? Typed(key) : ""; Post(() => Key(key, text)); };
        _guard.Lost += () => _dispatcher.BeginInvoke(lost);
    }

    public bool UserLeaves => _guard.UserLeaves;
    public bool Settling => _guard.Settling;

    public void HidePointer() { if (!_ended && _pointer.IsVisible) _pointer.MoveTo(-32000, -32000); }

    private (double X, double Y) At() { lock (_gate) return (_x / _scale, _y / _scale); }

    private void Move(int x0, int y0)
    {
        lock (_gate)
        {
            (_x, _y) = (Math.Clamp(x0, _screenLeft - _left, _width - 1), Math.Clamp(y0, 0, _height - 1));
            if (_moving) return;
            _moving = true;
        }
        Post(() =>
        {
            int px, py;
            lock (_gate) { _moving = false; (px, py) = (_x, _y); }
            if (!_used) { _used = true; MouseUsed?.Invoke(); }
            if (!_pointer.IsVisible) _pointer.Show(); // only once the mouse is used
            _pointer.MoveTo(_left + px, _top + py);
            // Beside the panel no row stays under the pointer; a slider that is held follows it.
            var (x, y) = px < 0 && _buttons == 0 ? (-1, -1) : (px / _scale, py / _scale);
            Call("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = "none", buttons = _buttons });
        });
    }

    private void Press(int button, bool down, double x, double y)
    {
        var bit = button switch { 0 => 1, 1 => 2, _ => 4 };
        _buttons = down ? _buttons | bit : _buttons & ~bit;
        Call("Input.dispatchMouseEvent", new { type = down ? "mousePressed" : "mouseReleased", x, y, button = button switch { 0 => "left", 1 => "right", _ => "middle" }, buttons = _buttons, clickCount = 1 });
    }

    private void Key(InputGuard.KeyPress key, string text)
    {
        var name = key.Key switch
        {
            0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x1B => "Escape", 0x21 => "PageUp", 0x22 => "PageDown", 0x23 => "End", 0x24 => "Home",
            0x25 => "ArrowLeft", 0x26 => "ArrowUp", 0x27 => "ArrowRight", 0x28 => "ArrowDown", 0x2D => "Insert", 0x2E => "Delete",
            0x10 or 0xA0 or 0xA1 => "Shift", 0x11 or 0xA2 or 0xA3 => "Control", >= 0x70 and <= 0x87 => "F" + (key.Key - 0x6F), _ => text.Length > 0 ? text : "Unidentified",
        };
        if (key.Key == 0x0D) text = "\r";
        var modifiers = (key.Ctrl ? 2 : 0) | (key.Shift ? 8 : 0);
        var code = (int)KeyChord.Plain(key.Key);
        if (key.Down && text.Length > 0) Call("Input.dispatchKeyEvent", new { type = "keyDown", key = name, text, windowsVirtualKeyCode = code, nativeVirtualKeyCode = code, modifiers });
        else Call("Input.dispatchKeyEvent", new { type = key.Down ? "rawKeyDown" : "keyUp", key = name, windowsVirtualKeyCode = code, nativeVirtualKeyCode = code, modifiers });
    }

    /// <summary>What the key types on this keyboard, "" for none.</summary>
    private static string Typed(InputGuard.KeyPress key)
    {
        if (key.Ctrl || key.Key is 0x08 or 0x09 or 0x0D or 0x1B) return "";
        var state = new byte[256];
        if (key.Shift) state[0x10] = 0x80;
        if (key.CapsLock) state[0x14] = 1;
        var text = new StringBuilder(8);
        var layout = GetKeyboardLayout(Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _));
        var n = ToUnicodeEx(key.Key, key.Scan, state, text, text.Capacity, 4 /* leaves the keyboard's own state alone */, layout);
        return n == 1 && !char.IsControl(text[0]) ? text.ToString(0, 1) : "";
    }

    private void Post(Action action) => _dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (!_ended) action(); });

    private async void Call(string method, object parameters)
    {
        try { if (_web.CoreWebView2 is { } core) await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters)); }
        catch (Exception ex) { if (!_ended) Log.Once("panel-input", "[panel] the page did not take the mouse or a key: " + ex.Message); }
    }

    public void Dispose()
    {
        if (_ended) return;
        _guard.Dispose();
        // The page must not keep a button or a row under the pointer.
        if (_buttons != 0) Press(0, false, -1, -1);
        Call("Input.dispatchMouseEvent", new { type = "mouseMoved", x = -1, y = -1, button = "none", buttons = 0 });
        _pointer.Close();
        Call("Emulation.setFocusEmulationEnabled", new { enabled = false });
        _ended = true;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ToUnicodeEx(uint key, uint scan, byte[] state, StringBuilder text, int size, uint flags, IntPtr layout);
}
