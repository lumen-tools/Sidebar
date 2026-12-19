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
    private int _originalSpeed = -1;
    private bool _hidden, _clipped;

    public CursorControl(bool clip, bool adjustSpeed, bool hide, float scale)
    {
        _clip = clip;
        _speed = adjustSpeed && scale > 1.01f;
        _hide = hide;

        if (_speed && SystemParametersInfoW(0x0070 /* SPI_GETMOUSESPEED */, 0, out int current, 0))
        {
            _originalSpeed = current;
            Remember();
            var slower = Math.Clamp((int)Math.Round(current / scale), 1, 20);
            SystemParametersInfoW(0x0071 /* SPI_SETMOUSESPEED */, 0, new IntPtr(slower), 0);
            Log.Info($"[frame-gen] cursor speed {current} -> {slower}");
        }
        if (_hide) Hide();
    }

    /// <summary>Called a few times a second: the clip follows the game, and is released while it is not in front.</summary>
    public void Update(bool gameInFront, WindowGeometry.Rect content)
    {
        if (!_clip) return;
        if (gameInFront)
        {
            var r = new RECT { Left = content.Left, Top = content.Top, Right = content.Right, Bottom = content.Bottom };
            ClipCursor(ref r);
            _clipped = true;
        }
        else if (_clipped)
        {
            ClipCursor(IntPtr.Zero);
            _clipped = false;
        }
    }

    private void Hide()
    {
        // Every standard pointer becomes an empty one; SPI_SETCURSORS puts the user's pointers back.
        Remember();
        var andMask = Enumerable.Repeat((byte)0xFF, 32 * 4).ToArray();
        var xorMask = new byte[32 * 4];
        foreach (var id in new uint[] { 32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651 })
        {
            var blank = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, andMask, xorMask);
            if (blank != IntPtr.Zero) SetSystemCursor(blank, id);
        }
        _hidden = true;
    }

    private void Remember() =>
        File.WriteAllText(StateFile, $"{_originalSpeed}\n{(_hide ? 1 : 0)}");

    public void Dispose()
    {
        if (_clipped) ClipCursor(IntPtr.Zero);
        if (_originalSpeed > 0) SystemParametersInfoW(0x0071, 0, new IntPtr(_originalSpeed), 0);
        if (_hidden) SystemParametersInfoW(0x0057 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0);
        try { File.Delete(StateFile); } catch { }
    }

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

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool ClipCursor(ref RECT r);
    [DllImport("user32.dll")] private static extern bool ClipCursor(IntPtr r);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, out int value, uint winIni);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, IntPtr value, uint winIni);
    [DllImport("user32.dll")] private static extern IntPtr CreateCursor(IntPtr inst, int x, int y, int w, int h, byte[] andPlane, byte[] xorPlane);
    [DllImport("user32.dll")] private static extern bool SetSystemCursor(IntPtr cursor, uint id);
}
