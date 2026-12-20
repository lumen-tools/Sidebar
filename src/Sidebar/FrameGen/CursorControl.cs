// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Runtime.InteropServices;

namespace Sidebar.FrameGen;

/// <summary>
/// Lossless Scaling's cursor options: Clip cursor (keeps the pointer inside the game), Adjust cursor speed (slower
/// pointer by the scale factor, so it moves as fast over the enlarged picture as before) and Hide cursor.
/// Changed Windows settings are written down first, so they come back even after a crash (at Sidebar's next start).
/// </summary>
internal sealed class CursorControl : IDisposable
{
    private static string StateFile => Path.Combine(AppPaths.DataDir, "cursor-restore.txt");

    private readonly bool _clip, _speed, _hide;
    private int _originalSpeed = -1, _slowerSpeed = -1;
    // Copies of the standard pointers, taken before they are replaced by empty ones (for drawing them ourselves).
    private readonly Dictionary<IntPtr, IntPtr> _originals = new();

    /// <summary>The pointer to draw for a pointer handle: the original look if Sidebar has hidden it, else itself.</summary>
    public IntPtr Original(IntPtr cursor) => _originals.TryGetValue(cursor, out var copy) ? copy : cursor;
    private bool _hidden, _clipped, _slowed;

    public CursorControl(bool clip, bool adjustSpeed, bool hide, float scale)
    {
        _clip = clip;
        _speed = adjustSpeed && scale > 1.01f;
        _hide = hide;

        if (_speed && SystemParametersInfoW(0x0070 /* SPI_GETMOUSESPEED */, 0, out int current, 0))
        {
            _originalSpeed = current;
            _slowerSpeed = Math.Clamp((int)Math.Round(current / scale), 1, 20);
            Log.Info($"[frame-gen] cursor speed {current} -> {_slowerSpeed} while the game is in front");
        }
    }

    /// <summary>
    /// Called a few times a second. All three options only act while the game is in front: in another window the
    /// pointer is free, at its normal speed and visible.
    /// </summary>
    public void Update(bool gameInFront, WindowGeometry.Rect content)
    {
        if (_clip && gameInFront)
        {
            var r = new RECT { Left = content.Left, Top = content.Top, Right = content.Right, Bottom = content.Bottom };
            if (!_clipped) Remember(); // so Sidebar frees the pointer if this engine is ended from outside
            // Only when the pointer can leave the game's picture. A game that holds the pointer itself (RDR2 in its
            // menus and while playing: a small area or a point in the middle) keeps its own clip: setting the
            // whole picture again four times a second freed the pointer it had caught, the game pulled it back,
            // and its menu and camera twitched diagonally.
            GetClipCursor(out var now);
            var inside = now.Left >= r.Left && now.Top >= r.Top && now.Right <= r.Right && now.Bottom <= r.Bottom;
            if (!inside) ClipCursor(ref r);
            _clipped = true;
        }
        else if (_clipped)
        {
            ClipCursor(IntPtr.Zero);
            _clipped = false;
        }

        if (_slowerSpeed > 0 && gameInFront != _slowed)
        {
            if (gameInFront) Remember();
            SystemParametersInfoW(0x0071 /* SPI_SETMOUSESPEED */, 0, new IntPtr(gameInFront ? _slowerSpeed : _originalSpeed), 0);
            _slowed = gameInFront;
        }

        if (_hide && gameInFront && !_hidden) Hide();
        else if (_hidden && !gameInFront) ShowAgain();
    }

    private void ShowAgain()
    {
        // Back from copies of the user's own pointers. SPI_SETCURSORS (Windows reloads every pointer from the
        // registry) ran each time Sidebar's panel came in or went with Lossless Scaling on, and the screen
        // flickered for about a second; it is only used once at the end (Dispose), to be exact.
        if (_byId.Count == StandardIds.Length)
            foreach (var (id, copy) in _byId)
            {
                var again = CopyIcon(copy);
                if (again != IntPtr.Zero) SetSystemCursor(again, id);
            }
        else SystemParametersInfoW(0x0057 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0);
        _hidden = false;
    }

    // The user's pointers by id, copied before the first hiding.
    private readonly Dictionary<uint, IntPtr> _byId = new();

    private void Hide()
    {
        // Every standard pointer becomes an empty one; SPI_SETCURSORS puts the user's pointers back.
        Remember();
        if (_originals.Count == 0)
            foreach (var id in StandardIds)
            {
                var system = LoadCursorW(IntPtr.Zero, new IntPtr(id));
                if (system != IntPtr.Zero && !_originals.ContainsKey(system)) _originals[system] = CopyIcon(system);
                if (system != IntPtr.Zero) _byId[id] = CopyIcon(system);
            }
        var andMask = Enumerable.Repeat((byte)0xFF, 32 * 4).ToArray();
        var xorMask = new byte[32 * 4];
        foreach (var id in StandardIds)
        {
            var blank = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, andMask, xorMask);
            if (blank != IntPtr.Zero) SetSystemCursor(blank, id);
        }
        _hidden = true;
    }

    private static readonly uint[] StandardIds = [32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651];

    private void Remember() =>
        File.WriteAllText(StateFile, $"{(_speed ? _originalSpeed : -1)}\n{(_hide ? 1 : 0)}");

    public void Dispose()
    {
        if (_clipped) ClipCursor(IntPtr.Zero);
        if (_slowed) SystemParametersInfoW(0x0071, 0, new IntPtr(_originalSpeed), 0);
        if (_hidden) SystemParametersInfoW(0x0057 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0); // exactly as set by the user
        _hidden = false;
        foreach (var copy in _originals.Values) if (copy != IntPtr.Zero) DestroyIcon(copy);
        _originals.Clear();
        foreach (var copy in _byId.Values) if (copy != IntPtr.Zero) DestroyIcon(copy);
        _byId.Clear();
        try { File.Delete(StateFile); } catch { }
    }

    /// <summary>After the engine process ended (Sidebar's side): the same as at start, and the pointer's area is freed.</summary>
    public static void RecoverAfterEngine()
    {
        lock (RecoverGate)
        {
            if (!File.Exists(StateFile)) return;
            ClipCursor(IntPtr.Zero);
            RecoverAtStart();
        }
    }

    private static readonly object RecoverGate = new();

    /// <summary>At Sidebar's start: puts pointer speed and pointers back if the engine did not end cleanly.</summary>
    public static void RecoverAtStart()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            var lines = File.ReadAllLines(StateFile);
            if (lines.Length > 0 && int.TryParse(lines[0], out var speed) && speed > 0) SystemParametersInfoW(0x0071, 0, new IntPtr(speed), 0);
            if (lines.Length > 1 && lines[1] == "1") SystemParametersInfoW(0x0057, 0, IntPtr.Zero, 0);
            File.Delete(StateFile);
            Log.Info("[frame-gen] pointer settings restored after an unclean end");
        }
        catch (Exception ex) { Log.Error("[frame-gen] pointer settings could not be restored", ex); }
    }

    [DllImport("user32.dll")] private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool ClipCursor(ref RECT r);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT r);
    [DllImport("user32.dll")] private static extern bool ClipCursor(IntPtr r);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, out int value, uint winIni);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, IntPtr value, uint winIni);
    [DllImport("user32.dll")] private static extern IntPtr CreateCursor(IntPtr inst, int x, int y, int w, int h, byte[] andPlane, byte[] xorPlane);
    [DllImport("user32.dll")] private static extern bool SetSystemCursor(IntPtr cursor, uint id);
}
