namespace Sidebar;

/// <summary>
/// The rules of the panel's shortcut, without Windows (so they can be tested): a few keys held, then the last one.
/// Keys are Windows' virtual key codes; left and right Ctrl, Alt, Shift and Win count as the same key.
/// </summary>
public static class KeyChord
{
    public const uint Back = 0x08, Escape = 0x1B, Shift = 0x10, Ctrl = 0x11, Alt = 0x12, Win = 0x5B;
    /// <summary>Insert: one key, hardly ever used by games or for writing. (Ctrl, Shift and Alt make characters in games react.)</summary>
    public static readonly uint[] Default = [0x2D];

    /// <summary>With Num Lock off the number pad sends Insert, Delete, Home ... too. Flags are the keyboard hook's: 1 the key itself, 0x10 sent by a program.</summary>
    public static bool OnNumberPad(uint key, uint flags) => (key is >= 0x21 and <= 0x28 or 0x2D or 0x2E) && (flags & 0x11) == 0;

    public static uint Plain(uint key) => key switch { 0xA0 or 0xA1 => Shift, 0xA2 or 0xA3 => Ctrl, 0xA4 or 0xA5 => Alt, 0x5C => Win, _ => key };
    public static bool IsModifier(uint key) => key is Shift or Ctrl or Alt or Win;

    /// <summary>Keys that are used while writing or moving about: alone, or with nothing but Shift, they cannot be a shortcut.</summary>
    private static bool ForWriting(uint key) =>
        key is Back or 0x09 or 0x0D or 0x14 or 0x20 or >= 0x21 and <= 0x28 or >= 0x30 and <= 0x5A or >= 0x60 and <= 0x6F or >= 0xBA and <= 0xE2;

    /// <summary>One to three keys, the last one no modifier, and nothing that is pressed all the time.</summary>
    public static bool Allowed(IReadOnlyList<uint>? keys)
    {
        if (keys is null || keys.Count is < 1 or > 3 || keys.Distinct().Count() != keys.Count) return false;
        if (keys.Any(k => k is 0 or Escape or > 0xFE || Plain(k) != k) || IsModifier(keys[^1])) return false;
        return keys.Take(keys.Count - 1).Any(k => k != Shift) || !ForWriting(keys[^1]);
    }

    /// <summary>The last key went down: are the others held, and no Ctrl, Alt, Shift or Win that does not belong to it?</summary>
    public static bool Matches(uint[] keys, uint pressed, Func<uint, bool> held)
    {
        if (keys.Length == 0 || pressed != keys[^1]) return false;
        for (var i = 0; i < keys.Length - 1; i++) if (!held(keys[i])) return false;
        foreach (var m in new[] { Shift, Ctrl, Alt, Win }) if (!keys.Contains(m) && held(m)) return false;
        return true;
    }
}
