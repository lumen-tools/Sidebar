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
/// Lossless Scaling starts (the panel was closed with a click into the game) never does, and it would wait for good:
/// then its Scale button is pressed, which counts and scales the same way.
/// </summary>
internal static class LsCountdown
{
    private const string ButtonName = "ScaleButton"; // its x:Name, which WPF gives out as the AutomationId

    /// <summary>
    /// Waits for the countdown and reports every number once, until it is over or <paramref name="go"/> says no.
    /// If the user leaves the game while it counts, the countdown is cancelled (reported as null), as Lossless Scaling
    /// would scale the window in front at the end, whatever it is; it counts again when the game comes back.
    /// Runs on a thread of its own (a question to another program can take a moment).
    /// </summary>
    public static void Watch(string processName, uint gamePid, Func<bool> go, Action<int?> number)
    {
        AutomationElement? button = null;
        int? last = null;
        string? idleText = null; // "Scale" in the user's language: what the button says at first
        string? error = null;
        var presses = 0;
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
                button ??= FindButton(processName);
                if (button is not null)
                {
                    var text = button.Current.Name;
                    if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    {
                        if (n > 0 && DateTime.UtcNow - away > TimeSpan.FromMilliseconds(400))
                        {
                            Log.Info($"[lossless] the game is not in front any more: countdown cancelled at {n}");
                            Press(button);
                            last = null; idle = null; presses = 0;
                            number(null);
                            Thread.Sleep(300);
                            continue;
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
                        return;
                    }
                    else if (text != (idleText ??= text)) return; // "Unscale" without a countdown: scaled with the hotkey already
                    else if (!inFront) idle = null; // it counts by itself once the game comes to the front
                    else if (DateTime.UtcNow - (idle ??= DateTime.UtcNow) > TimeSpan.FromSeconds(1) && presses < 2)
                    {
                        // A second time only if the first press met a countdown that had just begun (it ends it).
                        presses++;
                        idle = null;
                        Log.Info("[lossless] does not count although the game is in front: its Scale button is pressed");
                        Press(button);
                    }
                }
            }
            catch (Exception ex)
            {
                // Its window has closed or is not ready yet: looked for again.
                button = null;
                error = ex.GetType().Name + ": " + ex.Message;
                if (last is not null) return;
            }
            Thread.Sleep(button is null ? 200 : 50);
        }
        if (last is null && go())
            Log.Info("[lossless] no countdown seen (" + (error ?? (button is null ? "its Scale button was not found" : "it did not count")) + ")");
    }

    private static void Press(AutomationElement button) => ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static AutomationElement? FindButton(string processName)
    {
        var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, ButtonName);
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
