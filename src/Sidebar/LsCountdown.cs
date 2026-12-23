using System.Diagnostics;
using System.Globalization;
using System.Windows.Automation;

namespace Sidebar;

/// <summary>
/// Lossless Scaling's own countdown, read while it runs. Before it scales by itself ("Auto scale"), Lossless Scaling
/// counts down once a second to 0 on its "Scale" button and tries to scale at 0; then the button says "Unscale". Its
/// window is hidden while Sidebar runs, but the button can still be read through UI Automation (as a screen reader
/// does). Nothing is counted here: without Lossless Scaling's number there is none.
/// </summary>
internal static class LsCountdown
{
    private const string ButtonName = "ScaleButton"; // its x:Name, which WPF gives out as the AutomationId

    /// <summary>
    /// Waits for the countdown and reports every number once, until it is over or <paramref name="go"/> says no.
    /// Runs on a thread of its own (a question to another program can take a moment).
    /// </summary>
    public static void Watch(string processName, Func<bool> go, Action<int> number)
    {
        AutomationElement? button = null;
        int? last = null;
        string? error = null;
        var until = DateTime.UtcNow.AddSeconds(20); // it starts once the game is in front
        while (go() && (last is not null || DateTime.UtcNow < until))
        {
            try
            {
                button ??= FindButton(processName);
                if (button is not null)
                {
                    var text = button.Current.Name;
                    if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    {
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
