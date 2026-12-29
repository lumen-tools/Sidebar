using System.IO;
using NAudio.Wave;

namespace Sidebar;

/// <summary>
/// Which ASIO drivers are not running, for "(STOPPED)" in the Output list. A driver stays installed while its interface
/// is unplugged or used up by another program; only opening it shows whether it runs. So while the panel is open, every
/// driver is opened for a moment (never the one Sidebar plays on): all of them when the panel opens or a device comes or
/// goes, the stopped ones again every 5 s in the minute after that (an interface needs a moment to start), else every
/// minute: opening a driver can hold up Windows' own handling of the same sound chip. With the panel closed
/// nothing is opened. On a thread of its own: some drivers take seconds to say that the interface is missing.
/// </summary>
internal sealed class AsioPresence : IDisposable
{
    /// <summary>Held while a driver is opened for the check, so the engine never opens the same one at that moment.</summary>
    public readonly object Gate = new();
    public event Action? Changed;

    private readonly Func<string?> _inUse;
    private readonly Func<bool> _busy, _recent;
    private readonly object _lock = new();
    private readonly HashSet<string> _stopped = [];
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _open, _all, _end;

    // A driver that takes Sidebar down when it is opened: its name stays in the first file, and after the second time
    // it is not checked any more.
    private readonly string _checking = Path.Combine(AppPaths.DataDir, "asio-checking.txt");
    private readonly string _crashed = Path.Combine(AppPaths.DataDir, "asio-crashed.txt");
    private string[] _never = [];

    /// <param name="inUse">The driver Sidebar plays on (null: none); it is not opened a second time.</param>
    /// <param name="busy">The output is being switched: no check meanwhile.</param>
    /// <param name="recent">A device came or went a short time ago: stopped drivers are looked at more often.</param>
    public AsioPresence(Func<string?> inUse, Func<bool> busy, Func<bool> recent) { _inUse = inUse; _busy = busy; _recent = recent; }

    public string[] Stopped { get { lock (_lock) return [.. _stopped]; } }

    /// <summary>What is known of a driver now (also from the engine, when it opens one to play).</summary>
    public void Set(string driver, bool running)
    {
        bool changed;
        lock (_lock) changed = running ? _stopped.Remove(driver) : _stopped.Add(driver);
        if (!changed) return;
        Log.Info($"[asio] {driver}: {(running ? "running" : "stopped")}");
        Changed?.Invoke();
        _wake.Set();
    }

    public void PanelChanged(bool open)
    {
        _open = open;
        if (open) CheckAll();
    }

    /// <summary>A device came or went.</summary>
    public void CheckAll()
    {
        if (!_open || _end) return;
        _all = true;
        lock (_lock)
            if (_thread is null)
            {
                _thread = new Thread(Work) { IsBackground = true, Name = "Sidebar.AsioCheck" };
                _thread.SetApartmentState(ApartmentState.STA); // as ASIO drivers want it
                _thread.Start();
            }
        _wake.Set();
    }

    private void Work()
    {
        RememberCrash();
        while (!_end)
        {
            try
            {
                if (!_open) { _wake.WaitOne(); continue; }
                if (_busy()) { Thread.Sleep(500); continue; }
                var all = _all;
                _all = false;
                foreach (var driver in SurroundEngine.AsioDrivers())
                {
                    if (_end || !_open || _busy()) { _all |= all; break; }
                    if (driver == _inUse()) { Set(driver, true); continue; }
                    if (_never.Contains(driver)) continue;
                    bool stopped;
                    lock (_lock) stopped = _stopped.Contains(driver);
                    if (all || stopped) Check(driver);
                }
                bool again;
                lock (_lock) again = _stopped.Count > 0;
                if (!_all) _wake.WaitOne(!again ? Timeout.Infinite : _recent() ? 5000 : 60_000);
            }
            catch (Exception ex) { Log.Error("[asio] check failed", ex); Thread.Sleep(5000); }
        }
    }

    private void Check(string driver)
    {
        bool running;
        lock (Gate)
        {
            if (_end || driver == _inUse()) return; // chosen meanwhile
            try { File.WriteAllText(_checking, driver); } catch { }
            try { using var asio = new AsioOut(driver); running = true; }
            catch { running = false; }
            try { File.Delete(_checking); } catch { }
        }
        Set(driver, running);
    }

    private void RememberCrash()
    {
        try
        {
            if (File.Exists(_checking))
            {
                File.AppendAllLines(_crashed, [File.ReadAllText(_checking)]);
                File.Delete(_checking);
            }
            if (!File.Exists(_crashed)) return;
            _never = File.ReadAllLines(_crashed).GroupBy(n => n).Where(g => g.Count() >= 2).Select(g => g.Key).ToArray();
            if (_never.Length > 0) Log.Info($"[asio] not checked any more, Sidebar ended while opening them: {string.Join(", ", _never)}");
        }
        catch (Exception ex) { Log.Error("[asio] earlier checks could not be read", ex); }
    }

    public void Dispose()
    {
        _end = true;
        _wake.Set();
        // A check under way finishes first (but never holds up the end for long).
        if (Monitor.TryEnter(Gate, 3000)) Monitor.Exit(Gate);
    }
}
