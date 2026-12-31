using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Sidebar;

/// <summary>
/// Says that Sidebar has ended by itself, and starts it again if wanted. Shown by the small process beside Sidebar
/// (ControllerBridge.Watch). It does not take the focus: a game that runs goes on. It goes away by itself. The same is
/// kept in Windows' notifications, beside the clock, for whoever could not see it (a game in exclusive fullscreen).
/// </summary>
internal sealed class CrashNote : Window
{
    public const string Heading = "Sidebar has stopped unexpectedly";
    public const string GivenBack = "Your controller works as it does without Sidebar. A game that is running may have to be started again to find it.";
    public const string StillHidden = "Your controller could not be given back to Windows, so games may not find it. Start Sidebar again to use it in games.";
    private const int Seconds = 60;

    /// <summary>Waits until the note is closed. Not if a Sidebar runs again already.</summary>
    public static void Tell(bool controllerGivenBack)
    {
        if (SidebarRuns()) return;
        Log.Info($"[crash] Sidebar ended by itself: the user is told{(controllerGivenBack ? "" : " (also that a controller is still hidden)")}");
        var kept = Task.Run(() => Keep(controllerGivenBack ? GivenBack : StillHidden)); // the note does not wait for Windows
        var heard = Task.Run(Sound);
        new CrashNote(controllerGivenBack).ShowDialog();
        Task.WaitAll([kept, heard], 16000); // the sound comes late when Windows had to switch
    }

    /// <summary>
    /// Windows' notification sound, played here: Windows leaves it out while a game runs (Do not disturb). With surround
    /// on, Windows still plays to Hi-Fi Cable, where nothing is heard any more: first back to the real output.
    /// </summary>
    private static void Sound()
    {
        try
        {
            var switched = Uninstaller.RestoreDefaultDevice(afterCrash: true);
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "Windows Notify System Generic.wav");
            if (File.Exists(file)) { using var player = new System.Media.SoundPlayer(new MemoryStream(Woken(File.ReadAllBytes(file), switched ? 7 : 2))); player.PlaySync(); }
            else System.Media.SystemSounds.Exclamation.Play();
            Log.Info("[crash] sound played");
        }
        catch (Exception ex) { Log.Error("[crash] no sound", ex); }
    }

    /// <summary>
    /// The sound behind some seconds that nobody hears, then twice, and as loud as music: Windows' own is quiet and was lost in
    /// what played. USB headphones can also mute themselves while nothing plays and need a moment once something does. Not quite
    /// silence, as some of them stay asleep for that.
    /// </summary>
    internal static byte[] Woken(byte[] wav, int seconds)
    {
        if (wav.Length < 44 || BitConverter.ToInt16(wav, 20) != 1 || BitConverter.ToInt16(wav, 34) != 16) return wav; // not plain 16 bit
        var at = 12;
        while (at + 8 <= wav.Length && System.Text.Encoding.ASCII.GetString(wav, at, 4) != "data") at += 8 + BitConverter.ToInt32(wav, at + 4);
        if (at + 8 > wav.Length) return wav;
        var sound = wav.AsSpan(at + 8, Math.Min(BitConverter.ToInt32(wav, at + 4), wav.Length - at - 8)).ToArray();
        var peak = 1;
        for (var i = 0; i + 1 < sound.Length; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(sound, i)));
        for (var i = 0; i + 1 < sound.Length; i += 2) BitConverter.TryWriteBytes(sound.AsSpan(i), (short)(BitConverter.ToInt16(sound, i) * 29000 / peak));
        var before = new byte[BitConverter.ToInt32(wav, 28) * seconds]; // bytes per second
        for (var i = 0; i + 1 < before.Length; i += 2) BitConverter.TryWriteBytes(before.AsSpan(i), (short)(i / 64 % 2 == 0 ? 1 : -1));
        using var made = new MemoryStream();
        made.Write(wav, 0, at + 4);
        made.Write(BitConverter.GetBytes(before.Length + 2 * sound.Length));
        made.Write(before);
        made.Write(sound);
        made.Write(sound);
        var all = made.ToArray();
        BitConverter.TryWriteBytes(all.AsSpan(4), all.Length - 8);
        return all;
    }

    public const string WindowsName = "lumen-tools.Sidebar"; // under it, Windows keeps Sidebar's notifications
    private const string WindowsKey = @"Software\Classes\AppUserModelId\" + WindowsName;
    public const string SettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings\" + WindowsName; // made by Windows

    /// <summary>Into Windows' notifications, without a second pop-up beside the note.</summary>
    private static void Keep(string text)
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(WindowsKey)) key.SetValue("DisplayName", "Sidebar");
            var xml = new XmlDocument();
            xml.LoadXml($"<toast><visual><binding template=\"ToastGeneric\"><text>{Heading}</text><text>{text} (Start menu: Open Sidebar)</text></binding></visual><audio silent=\"true\"/></toast>");
            ToastNotificationManager.CreateToastNotifier(WindowsName).Show(new ToastNotification(xml) { SuppressPopup = true });
        }
        catch (Exception ex) { Log.Error("[crash] not in Windows' notifications", ex); }
    }

    /// <summary>For the uninstaller.</summary>
    public static void Forget()
    {
        try { ToastNotificationManager.History.Clear(WindowsName); } catch { }
        foreach (var key in new[] { WindowsKey, SettingsKey })
            try { Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false); } catch { }
    }

    public static bool SidebarRuns()
    {
        if (!Mutex.TryOpenExisting(App.MutexName, out var running)) return false;
        running.Dispose();
        return true;
    }

    private CrashNote(bool controllerGivenBack)
    {
        Title = Heading;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(32, 32, 32));
        Left = Top = -32000; // placed once its size is known
        var start = Key("Start Sidebar again");
        start.Click += (_, _) => { Start(); Close(); };
        var close = Key("Close");
        close.Click += (_, _) => Close();
        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(80, 80, 80)), BorderThickness = new Thickness(1), Padding = new Thickness(20, 16, 20, 16),
            Child = new StackPanel
            {
                Width = 340,
                Children =
                {
                    Text(Heading, 16, FontWeights.SemiBold),
                    Text(controllerGivenBack ? GivenBack : StillHidden, 13, FontWeights.Normal),
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0), Children = { start, close } },
                },
            },
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr((ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW));
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            (Left, Top) = (area.Right - ActualWidth - 16, area.Bottom - ActualHeight - 16);
        };
        var shown = Environment.TickCount64;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => { if (Environment.TickCount64 - shown > Seconds * 1000 || SidebarRuns()) Close(); };
        Closed += (_, _) => timer.Stop();
        timer.Start();
    }

    private static TextBlock Text(string text, double size, FontWeight weight) => new()
    {
        Text = text, FontFamily = new FontFamily("Segoe UI"), FontSize = size, FontWeight = weight, Foreground = Brushes.White,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
    };

    private static Button Key(string text) => new() { Content = text, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0), FontSize = 13, Focusable = false };

    private static void Start()
    {
        try { using var p = Process.Start(new ProcessStartInfo(UiAccess.StarterExe, "--autostart") { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory }); }
        catch (Exception ex) { Log.Error("[crash] Sidebar could not be started again", ex); }
    }
}
