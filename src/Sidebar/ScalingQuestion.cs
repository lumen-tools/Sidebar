namespace Sidebar;

/// <summary>
/// "Couldn't scale": which games Lossless Scaling is off for, and the panel's question about it. Every try that fails asks,
/// and the question stays - with the panel closed and opened, with the game or Sidebar started again - until Lossless
/// Scaling really scales the game or is switched off. "Yes" only allows one more try; it does not take the question away.
/// </summary>
internal sealed class ScalingQuestion(Func<string?, bool> asked, Action<string, bool> ask, Action changed)
{
    private volatile string? _trying; // the game (file name) that has one more try

    /// <summary>The panel shows the question for this game.</summary>
    public bool Asked(string? exe) => asked(exe);

    /// <summary>Lossless Scaling stays off for this game.</summary>
    public bool IsOff(string exe) => asked(exe) && !Same(_trying, exe);

    /// <summary>"Yes": one more try, once the panel has closed.</summary>
    public void TryAgain(string exe)
    {
        _trying = exe;
        Log.Info($"[lossless] one more try for {exe}");
        changed();
    }

    public void Failed(string exe)
    {
        if (Same(_trying, exe)) _trying = null;
        ask(exe, true);
        Log.Info($"[lossless] could not scale {exe}: the panel asks");
        changed();
    }

    public void Scaled(string exe)
    {
        if (Same(_trying, exe)) _trying = null;
        if (!asked(exe)) return;
        ask(exe, false);
        changed();
    }

    /// <summary>The user has switched Lossless Scaling off or on by hand.</summary>
    public void Switched(string exe)
    {
        _trying = null;
        ask(exe, false);
    }

    /// <summary>The panel was opened: a try that was still under way is over, the question is still there.</summary>
    public void Interrupted()
    {
        if (_trying is null) return;
        _trying = null;
        changed();
    }

    /// <summary>Another game, or none. The same game with a new window (it does that when its screen mode is changed) keeps its try.</summary>
    public void GameChanged(string? exe) { if (exe is null || !Same(_trying, exe)) _trying = null; }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
