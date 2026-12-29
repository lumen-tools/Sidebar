using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Sidebar;

/// <summary>
/// Windows' dialogs for opening and saving a file. Sidebar runs with uiAccess, and with it a dialog of its own lay above
/// everything, also above the on-screen keyboard, whose keys it covered. So SidebarStart.exe (the same program without
/// uiAccess) shows it: above the game, below the keyboard. While the keyboard is out, the dialog ends above it.
/// </summary>
internal static class FileDialogs
{
    public sealed record Wanted(bool Save, string Title, string Filter, string Extension, string Name, int X, int Y, int Sidebar);

    public const string Argument = "--file-dialog";

    // ---------- in Sidebar ----------

    /// <summary>Shows it and waits, while Sidebar goes on. Null: cancelled. ok false: it could not be shown.</summary>
    public static string[]? Ask(Wanted wanted, out bool ok)
    {
        ok = false;
        try
        {
            var text = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(wanted));
            using var p = Process.Start(new ProcessStartInfo(StarterExe, $"{Argument} {text}")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory,
            });
            if (p is null) return null;
            Native.AllowSetForegroundWindow(p.Id);
            var frame = new DispatcherFrame();
            var answer = "";
            p.OutputDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) answer = line; };
            p.BeginOutputReadLine();
            Task.Run(() => { try { p.WaitForExit(); } finally { frame.Continue = false; } });
            Dispatcher.PushFrame(frame);
            if (p.ExitCode != 0 || answer == "") { Log.Error($"[dialog] ended without an answer ({p.ExitCode})"); return null; }
            ok = true;
            return JsonSerializer.Deserialize<string[]>(answer) is { Length: > 0 } files ? files : null;
        }
        catch (Exception ex) { Log.Error("[dialog] could not be shown", ex); return null; }
    }

    /// <summary>For tests.</summary>
    internal static string StarterExe { get; set; } = UiAccess.StarterExe;

    // ---------- in SidebarStart.exe ----------

    public static int Run(string[] args)
    {
        try
        {
            var wanted = JsonSerializer.Deserialize<Wanted>(Convert.FromBase64String(args[1]))!;
            // The dialog belongs to a window that is not to be seen and lies above the others, as the dialog then does too.
            var owner = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent, ShowInTaskbar = false,
                Topmost = true, Width = 1, Height = 1, WindowStartupLocation = WindowStartupLocation.Manual, Title = wanted.Title,
            };
            owner.Show();
            var hwnd = new WindowInteropHelper(owner).Handle;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, wanted.X, wanted.Y, 1, 1, 0);
            var place = new Place(hwnd, wanted);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            timer.Tick += (_, _) => place.Look();
            timer.Start();
            string[] files = [];
            if (wanted.Save)
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { Title = wanted.Title, Filter = wanted.Filter, DefaultExt = wanted.Extension, AddExtension = true, OverwritePrompt = true, FileName = wanted.Name };
                if (dialog.ShowDialog(owner) == true) files = [dialog.FileName];
            }
            else
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Title = wanted.Title, Filter = wanted.Filter, Multiselect = true, CheckFileExists = true };
                if (dialog.ShowDialog(owner) == true) files = dialog.FileNames;
            }
            timer.Stop();
            using var output = Console.OpenStandardOutput();
            output.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(files) + "\n"));
            output.Flush();
            return 0;
        }
        catch (Exception ex) { Log.Error("[dialog] failed", ex); return 1; }
    }

    /// <summary>Keeps the dialog where it can be used: in front, not under a picture of Sidebar's engines, above the keyboard.</summary>
    private sealed class Place(IntPtr owner, Wanted wanted)
    {
        private IntPtr _dialog;
        private Native.RECT _own;       // where it was before the keyboard came
        private Native.RECT? _keyboard; // what it stands above
        private int _looks;

        public void Look()
        {
            _looks++;
            if (_looks % 16 == 0 && !Runs(wanted.Sidebar)) Environment.Exit(2);
            if (_dialog == IntPtr.Zero)
            {
                var found = GetWindow(owner, 6 /* GW_ENABLEDPOPUP */);
                if (found == IntPtr.Zero || found == owner || !IsWindowVisible(found) || !Native.GetWindowRect(found, out _own)) return;
                _dialog = found;
                Center();
                Native.SetForegroundWindow(found);
                return;
            }
            if (!Native.IsWindow(_dialog)) { _dialog = IntPtr.Zero; return; }
            Raise();
            var keyboard = TouchKeyboard.Shown();
            if (keyboard is { } k && !(Native.GetWindowRect(_dialog, out var now) && now.Left < k.Right && now.Right > k.Left)) keyboard = null; // on another screen
            if (Same(keyboard, _keyboard)) return;
            if (keyboard is { } over)
            {
                if (_keyboard is null) Native.GetWindowRect(_dialog, out _own);
                var top = Screen().rcMonitor.Top;
                var (width, height) = (_own.Right - _own.Left, _own.Bottom - _own.Top);
                // As high as there is room. The dialog has a least height of its own: then its upper end goes, never the name and the buttons.
                Native.SetWindowPos(_dialog, IntPtr.Zero, _own.Left, top, width, Math.Min(height, over.Top - top), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                Native.GetWindowRect(_dialog, out var got);
                var y = Math.Min(over.Top - (got.Bottom - got.Top), _own.Top);
                Native.SetWindowPos(_dialog, IntPtr.Zero, _own.Left, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                Log.Info($"[dialog] on-screen keyboard at {over.Left},{over.Top} {over.Right - over.Left}x{over.Bottom - over.Top}: the dialog ends above it, {width}x{got.Bottom - got.Top} (was {width}x{height})");
            }
            else Native.SetWindowPos(_dialog, IntPtr.Zero, _own.Left, _own.Top, _own.Right - _own.Left, _own.Bottom - _own.Top, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            _keyboard = keyboard;
        }

        private static bool Same(Native.RECT? a, Native.RECT? b) =>
            a is null == b is null && (a is not { } x || b is not { } y || (x.Left == y.Left && x.Top == y.Top && x.Right == y.Right && x.Bottom == y.Bottom));

        private Native.MONITORINFO Screen()
        {
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            Native.GetMonitorInfo(Native.MonitorOf(owner), ref info);
            return info;
        }

        /// <summary>In the middle of the screen the game is on.</summary>
        private void Center()
        {
            var r = Screen().rcMonitor;
            var (width, height) = (_own.Right - _own.Left, _own.Bottom - _own.Top);
            Native.SetWindowPos(_dialog, IntPtr.Zero, r.Left + Math.Max(0, (r.Right - r.Left - width) / 2), r.Top + Math.Max(0, (r.Bottom - r.Top - height) / 2), 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            Native.GetWindowRect(_dialog, out _own);
        }

        /// <summary>WinGlass shows the shaded game above all normal windows: the dialog goes back above it.</summary>
        private void Raise()
        {
            var above = _dialog;
            for (var i = 0; i < 300 && (above = GetWindow(above, 3 /* GW_HWNDPREV */)) != IntPtr.Zero; i++)
            {
                if (!IsWindowVisible(above) || Native.IsIconic(above) || !Native.GetWindowRect(above, out var r)) continue;
                if (r.Right <= _own.Left || r.Left >= _own.Right || r.Bottom <= _own.Top || r.Top >= _own.Bottom) continue;
                if (System.IO.Path.GetFileNameWithoutExtension(Native.GetProcessPath(Native.PidOf(above)) ?? "") is not { } name
                    || !name.Equals("WinGlass", StringComparison.OrdinalIgnoreCase) && !name.Equals("LosslessScaling", StringComparison.OrdinalIgnoreCase)) continue;
                Native.SetWindowPos(_dialog, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Log.Once("dialog-raised", $"[dialog] {name} was in front of it: put back above it");
                return;
            }
        }

        private static bool Runs(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
}
