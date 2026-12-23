using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;

namespace Sidebar;

/// <summary>
/// Lossless Scaling's own countdown, read while it runs. Before it scales by itself ("Auto scale"), Lossless Scaling
/// counts down once a second to 0 on its "Scale" button and tries to scale at 0; then the button says "Unscale". Its
/// window is hidden while Sidebar runs, but the button can still be read through UI Automation (as a screen reader
/// does). Nothing is counted here: without Lossless Scaling's number there is none.
///
/// Lossless Scaling starts to count only when a window comes to the front. A game that is in front already when
/// Lossless Scaling starts never does, and it would wait for good. Then Windows' "came to the front" is announced for
/// the game once more, which Lossless Scaling waits for. Pressing its Scale button is only the second choice: it takes
/// the focus, and an exclusive full screen game minimizes itself (2.2.5).
/// </summary>
internal static class LsCountdown
{
    private const string ButtonName = "ScaleButton"; // its x:Name, which WPF gives out as the AutomationId

    /// <summary>
    /// Waits for the countdown and reports every number once, until it is over or <paramref name="go"/> says no.
    /// False if the user left the game while it counted: Lossless Scaling could scale another window at the end.
    /// Runs on a thread of its own (a question to another program can take a moment).
    /// </summary>
    public static bool Watch(string processName, uint gamePid, Func<bool> go, Action<int> number)
    {
        AutomationElement? button = null;
        int? last = null;
        string? idleText = null; // "Scale" in the user's language: what the button says at first
        string? error = null;
        var presses = 0;
        var announced = 0;
        DateTime? away = null; // since when the game has not been in front
        DateTime? idle = null; // since when the game has been in front without a countdown
        var until = DateTime.UtcNow.AddSeconds(20); // it starts once the game is in front
        while (go() && (last is not null || DateTime.UtcNow < until))
        {
            var inFront = Native.InFront(gamePid);
            if (inFront) away = null; else away ??= DateTime.UtcNow;
            if (!inFront && last is null) until = DateTime.UtcNow.AddSeconds(20);
            try
            {
                button ??= Find(processName, ButtonName);
                if (button is not null)
                {
                    var text = button.Current.Name;
                    if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    {
                        if (n > 0 && DateTime.UtcNow - away > TimeSpan.FromMilliseconds(400))
                        {
                            Log.Info($"[lossless] the game is not in front any more: countdown cancelled at {n}");
                            return false;
                        }
                        if (n != last)
                        {
                            if (last is null) Log.Info($"[lossless] its countdown runs, from {n}");
                            last = n;
                            number(n);
                        }
                    }
                    else if (last is not null)
                    {
                        Log.Info($"[lossless] its countdown is over at {last}");
                        return true;
                    }
                    else if (text != (idleText ??= text)) return true; // "Unscale" without a countdown: scaled with the hotkey already
                    else if (!inFront) idle = null; // it counts by itself once the game comes to the front
                    else if (DateTime.UtcNow - (idle ??= DateTime.UtcNow) > TimeSpan.FromMilliseconds(700) && announced < 2)
                    {
                        announced++;
                        idle = null;
                        Log.Info("[lossless] does not count although the game is in front: told that it is");
                        Native.NotifyWinEvent(Native.EVENT_SYSTEM_FOREGROUND, Native.GetForegroundWindow(), 0 /* OBJID_WINDOW */, 0);
                    }
                    else if (DateTime.UtcNow - idle > TimeSpan.FromSeconds(1) && presses < 2)
                    {
                        // A second time only if the first press met a countdown that had just begun (it ends it).
                        presses++;
                        idle = null;
                        Log.Info("[lossless] still does not count: its Scale button is pressed");
                        Press(button);
                    }
                }
            }
            catch (Exception ex)
            {
                // Its window has closed or is not ready yet: looked for again.
                button = null;
                error = ex.GetType().Name + ": " + ex.Message;
                if (last is not null) return true;
            }
            Thread.Sleep(button is null ? 200 : 50);
        }
        if (last is null && go())
            Log.Info("[lossless] no countdown seen (" + (error ?? (button is null ? "its Scale button was not found" : "it did not count")) + ")");
        return true;
    }

    /// <summary>
    /// Scaling mode Manual, as in Lossless Scaling itself: its Scale button is pressed, it counts down and scales the
    /// window that is in front at the end, whatever it is. False if it did not count.
    /// </summary>
    public static bool Manual(string processName, Func<bool> go, Action<int> number, Action pressed)
    {
        AutomationElement? button = null;
        int? last = null;
        var until = DateTime.UtcNow.AddSeconds(15);
        var done = false;
        while (go() && (last is not null || DateTime.UtcNow < until))
        {
            try
            {
                button ??= Find(processName, ButtonName);
                if (button is not null)
                {
                    if (int.TryParse(button.Current.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    {
                        if (n != last) { last = n; number(n); }
                    }
                    else if (last is not null)
                    {
                        Log.Info($"[lossless] its countdown is over at {last}");
                        return true;
                    }
                    else if (!done)
                    {
                        done = true;
                        Log.Info("[lossless] its Scale button is pressed");
                        Press(button);
                        pressed();
                    }
                }
            }
            catch (Exception ex)
            {
                button = null;
                if (last is not null) return true;
                if (DateTime.UtcNow > until) Log.Info("[lossless] its Scale button could not be used: " + ex.Message);
            }
            Thread.Sleep(button is null ? 200 : 50);
        }
        return false;
    }

    /// <summary>What Lossless Scaling says about the last try ("StatusString" in its window), for the log.</summary>
    public static string Message(string processName)
    {
        try { return Find(processName, "StatusString")?.Current.Name ?? ""; }
        catch { return ""; }
    }

    private static void Press(AutomationElement button) => ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static AutomationElement? Find(string processName, string id)
    {
        var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, id);
        foreach (var p in Process.GetProcessesByName(processName))
            using (p)
                foreach (var hwnd in LsController.WindowsOf((uint)p.Id))
                {
                    // Only its WPF windows: the picture window and Windows' helper windows have no button.
                    if (!Native.ClassOf(hwnd).StartsWith("HwndWrapper[", StringComparison.Ordinal)) continue;
                    try { if (AutomationElement.FromHandle(hwnd)?.FindFirst(TreeScope.Descendants, condition) is { } found) return found; }
                    catch (ElementNotAvailableException) { } // this one has just closed
                }
        return null;
    }
}
