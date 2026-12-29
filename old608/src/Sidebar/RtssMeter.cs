using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace Sidebar;

/// <summary>
/// Live Meter in the RTSS overlay: eight labelled bars (L, R, C, Lfe, Lss, Rss, Lrs, Rrs) at the top right of the game,
/// where Live Meter's own window sits and as big (it follows the scaling set in Windows). RTSS lets several programs put text into its overlay at once, each into a slot of
/// its own: the MangoHud overlay is in the Overlay editor's slot, the meter in Sidebar's. So it is switched on and off
/// live, and the overlay itself stays as it is. Always eight bars, whatever plays: with stereo only L and R move.
/// Header, colours, sizes, the range (-60 to 0 dB), the calm release and the line with the routing are Live Meter's.
/// </summary>
internal sealed class RtssMeter : IDisposable
{
    private const string Owner = "SidebarLiveMeter";
    public static readonly string[] Channels = ["L", "R", "C", "Lfe", "Lss", "Rss", "Lrs", "Rrs"];

    private readonly Func<(string[] Names, float[] Levels)?> _surround;
    private readonly Func<(string Device, string Output, string Routing)> _playing;
    private readonly string _rtss;
    private readonly Audio.LoopbackMeter _windows = new(); // surround off: what Windows plays to its output
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _end;
    private volatile Target? _target;

    private sealed record Target(uint Pid, string Exe, string? Layout, IntPtr Window, int Size);

    /// <param name="surround">Names and peaks since the last call while Sidebar's sound engine plays, else null.</param>
    /// <param name="playing">What it measures then, where that plays to, and the line with the channel routing.</param>
    /// <param name="rtss">The folder of Sidebar's RTSS.</param>
    public RtssMeter(Func<(string[] Names, float[] Levels)?> surround, Func<(string Device, string Output, string Routing)> playing, string rtss)
    {
        _surround = surround;
        _playing = playing;
        _rtss = rtss;
    }

    /// <summary>Shows the meter in this game (null: nowhere). The font comes from the overlay's layout. Size: 0 small, 1 medium, 2 large.</summary>
    public void Show(GameInfo? game, string? layout, int size)
    {
        Target? target = null;
        if (game is not null)
        {
            var pid = Native.PidOf(game.Window);
            if (pid != 0) target = new Target(pid, game.Exe, layout, game.Window, size);
            else if (_target?.Exe == game.Exe) return; // between two windows of the same game
        }
        if (target == _target) return;
        if ((target is null) != (_target is null)) Log.Info($"[overlay] RTSS live meter {(target is null ? "off" : "on in " + target.Exe)}");
        _target = target;
        if (target is not null && _thread is null)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "Sidebar.RtssMeter" };
            _thread.Start();
        }
        _wake.Set();
    }

    private void Run()
    {
        var shown = new float[8];
        var clock = new Stopwatch();
        var shownIn = false;      // our slot has something in it
        Target? styled = null;
        var style = Style.Default;
        string? lastText = null;
        var lastBars = new int[8];
        var forced = 0L;
        var setup = "";
        var (statusAt, statusFor, other) = (0L, "", (Output: "", Routing: ""));
        while (!_end)
        {
            var target = _target;
            if (target is null)
            {
                _windows.Stop();
                if (shownIn) { Clear(); shownIn = false; }
                Array.Clear(shown);
                lastText = null;
                clock.Reset();
                _wake.WaitOne();
                continue;
            }
            try
            {
                if (!ReferenceEquals(target, styled)) { styled = target; style = Style.Of(target.Layout, Modern(_rtss)); lastText = null; }

                var meter = _surround();
                var (device, output, routing) = meter is not null ? _playing() : ("", "", "");
                if (meter is null) { if (!_windows.Running) _windows.Start(); meter = _windows.Take(); }
                else if (_windows.Running) _windows.Stop();
                if (device.Length == 0)
                {
                    device = _windows.Device;
                    // Sidebar's own sound is off: perhaps another program tells what it does with this device's sound.
                    if (Environment.TickCount64 - statusAt >= 1000 || device != statusFor)
                    {
                        (statusAt, statusFor) = (Environment.TickCount64, device);
                        other = StatusFile("Virtual Surround Host", "VSH", device) ?? StatusFile("Skylight Horizon 360", "Skylight", device) ?? ("", "");
                    }
                    (output, routing) = other;
                }
                if (meter is { } known) setup = Setup(known.Names.Length);

                // Up at once, down slowly: 7 % less every 33 ms, as in Live Meter.
                var release = (float)Math.Pow(0.93, clock.IsRunning ? Math.Min(clock.Elapsed.TotalMilliseconds, 1000) / 33.0 : 1);
                clock.Restart();
                for (var i = 0; i < 8; i++) shown[i] *= release;
                if (meter is { } m)
                    for (var i = 0; i < Math.Min(m.Names.Length, m.Levels.Length); i++)
                        if (Position(m.Names, i) is var at and >= 0 && m.Levels[i] > shown[at]) shown[at] = m.Levels[i];

                var bars = shown.Select(Height).ToArray();
                // Written when something changed, and once a second in any case (RTSS started again meanwhile).
                var due = Environment.TickCount64 - forced >= 1000;
                if (due || lastText is null || !bars.AsSpan().SequenceEqual(lastBars))
                {
                    if (Write(target, style, new Labels(device, setup, output, routing), bars, ref lastText)) shownIn = true;
                    lastBars = bars;
                    if (due) forced = Environment.TickCount64;
                }
                Log.Clear("rtss-meter");
            }
            catch (FileNotFoundException) { lastText = null; } // RTSS is not there (it starts again for another layout)
            catch (Exception ex) { Log.Once("rtss-meter", "[overlay] RTSS live meter: " + ex.Message); }
            _wake.WaitOne(33);
        }
        _windows.Stop();
        if (shownIn) Clear();
    }

    /// <summary>
    /// The small file in which Virtual Surround Host (3.5.2) and Skylight Horizon 360 (0.3.3) tell Live Meter the device
    /// they record, their channel routing and their output, read as Live Meter does. It is written every two seconds.
    /// </summary>
    private static (string Output, string Routing)? StatusFile(string folder, string writer, string measured)
    {
        try
        {
            var file = new FileInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), folder, "status.txt"));
            if (measured.Length == 0 || !file.Exists || DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromSeconds(6)) return null;
            var values = new Dictionary<string, string>();
            foreach (var line in File.ReadAllLines(file.FullName))
                if (line.IndexOf('=') is var at and > 0) values[line[..at]] = line[(at + 1)..].Trim();
            if (!string.Equals(values.GetValueOrDefault("device"), measured, StringComparison.OrdinalIgnoreCase)) return null;
            var routing = values.GetValueOrDefault("routing") switch
            {
                "standard" => "Standard routing", "swapped" => "Side/Rear swapped", "custom" => "Custom routing", _ => null,
            };
            var name = values.GetValueOrDefault("name") is { Length: > 0 } own ? own : writer;
            return routing is null ? null : (values.GetValueOrDefault("output") ?? "", $"{name}: {routing}");
        }
        catch { return null; } // being written at this moment: read again in a second
    }

    /// <summary>The bar a channel belongs to, by its name: 5.1's Ls and Rs are the side channels.</summary>
    internal static int Position(string[] names, int index)
    {
        var at = Array.IndexOf(Channels, names[index]);
        if (at >= 0) return at;
        return names[index] switch
        {
            "Ls" => 4, "Rs" => 5,
            "M" or "1" => 0, "2" => 1,
            "3" when names.Length == 4 => 6, "4" when names.Length == 4 => 7, // four speakers: the back ones
            _ => -1,
        };
    }

    /// <summary>A bar's height in percent: -60 dB to 0 dB.</summary>
    internal static int Height(float level) =>
        level <= 0.001f ? 0 : (int)Math.Round(Math.Clamp((20 * Math.Log10(level) + 60) / 60, 0, 1) * 100);

    private static string Setup(int channels) => channels switch { 1 => "Mono", 2 => "Stereo", 4 => "Quad", 6 => "5.1", 8 => "7.1", _ => channels + " ch" };

    /// <summary>The header (device and speaker setup), where the sound goes from there, and the line below the bars (empty: none).</summary>
    internal sealed record Labels(string Device, string Setup, string Output, string Routing);

    /// <summary>
    /// The font of the overlay's layout (all of RTSS's overlay has one font; the meter's sizes are shares of it), where
    /// the overlay's bar ends, and whether RTSS knows the tags for the font and for rounded corners (7.3.7 and newer).
    /// </summary>
    internal sealed record Style(string Font, int FontHeight, int Below, bool Modern)
    {
        public static readonly Style Default = new("", 20, 33, false);

        public static Style Of(string? layout, bool modern)
        {
            try
            {
                if (layout is null || !File.Exists(layout)) return Default with { Modern = modern };
                var lines = File.ReadAllLines(layout, Encoding.Latin1);
                string? Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim();
                if (!int.TryParse(Value("FontHeight"), out var height) || height == 0) return Default with { Modern = modern };
                var font = modern ? $"<FNT={Value("FontFace") ?? "Unispace"},{height},{Value("FontWeight") ?? "700"},{Value("ZoomRatio") ?? "1"}>" : "";
                return new Style(font, Math.Abs(height), (int)Math.Ceiling(31 * Math.Abs(height) / 20.0) + 2, modern);
            }
            catch { return Default with { Modern = modern }; }
        }
    }

    /// <summary>RTSS 7.3.7 brought the font tag and rounded bars together; its file version did not change, so its hook library is asked.</summary>
    private static bool Modern(string rtss)
    {
        try { return File.ReadAllBytes(Path.Combine(rtss, "RTSSHooks64.dll")).AsSpan().IndexOf("<FNT"u8) >= 0; }
        catch { return false; }
    }

    /// <summary>
    /// The meter as RTSS's hypertext, written the way its own Overlay editor does it: every part is a layer (L) at a
    /// fixed place (P) with a fixed size (E), a filled area is a bar over the whole layer (B=0,0 and a backspace), and
    /// the moving bars are the embedded objects (OBJ) that follow one another in the slot's buffer.
    /// </summary>
    /// <param name="scale">Live Meter's size: 1 at 1080p (PanelScale.ForMeter).</param>
    internal static string Text(Style style, Labels labels, int screenWidth, double scale, int size = 1)
    {
        int Px(double v) => Math.Max(1, (int)Math.Round(v * scale, MidpointRounding.AwayFromZero));
        int Share(double font) => Math.Max(10, (int)Math.Round(100 * font * scale / style.FontHeight)); // % of the overlay's font
        // Live Meter's sizes (overlayLayout and placeOverlay in its main.cpp): the large one has larger text too.
        var big = size == 2 ? 1.2 : 1.0;
        double labelFont = 10 * big, headerFont = 11 * big;
        int padding = Px(10), barWidth = Px(size switch { 0 => 12, 2 => 26, _ => 18 }), gap = Px(4), barHeight = Px(size switch { 0 => 56, 2 => 120, _ => 80 });
        int label = Px(14 * big), header = Px(18 * big);
        var width = 2 * padding + 8 * barWidth + 7 * gap;
        var output = labels.Output.Length > 0 ? label + Px(4) : 0;
        var height = 2 * padding + header + output + barHeight + 2 + label + (labels.Routing.Length > 0 ? label + Px(2) : 0);
        var left = screenWidth - width - Px(16);
        var top = Math.Max(Px(16) + Px(40), style.Below + Px(8)); // lower only below an overlay with a larger bar

        var sb = new StringBuilder(style.Font);
        var layer = FirstLayer;
        void Area(int x, int y, int w, int h, int radius, string colour) => sb.Append(CultureInfo.InvariantCulture,
            $"<P={x},{y}><L{layer++}><C={colour}><B=0,0{(style.Modern ? ",R" + radius : "")}>\b<C><E={w},{h}> ");
        void Line(int x, int y, int w, int h, int align, double font, string text) => sb.Append(CultureInfo.InvariantCulture,
            $"<P={x},{y}><L{layer++}><E={w},{h},{align}><S={Share(font)}><C=A1A1A6>{text}<C><S>");

        Area(left, top, width, height, Px(5), "E12A2A2A");
        Line(left + padding, top + padding, width - 2 * padding, header, 0, headerFont, Header(labels, (width - 2 * padding) / (headerFont * scale * CharWidth)));
        if (output > 0)
            Line(left + padding, top + padding + header - Px(3), width - 2 * padding, label, 0, labelFont,
                Shorten("to " + Plain(labels.Output), (width - 2 * padding) / (labelFont * scale * CharWidth)));
        var y = top + padding + header + output;
        for (var i = 0; i < 8; i++)
        {
            var x = left + padding + i * (barWidth + gap);
            // A light veil that makes Live Meter's 3A3A3C out of the background and stays as see-through as that is.
            Area(x, y, barWidth, barHeight, Px(2), "337A7A84");
            sb.Append(CultureInfo.InvariantCulture, $"<P={x},{y}><L{layer++}><E={barWidth},{barHeight}><C=0A84FF><OBJ={i * ObjectSize:X}><C>");
            Line(x - gap, y + barHeight + 2, barWidth + 2 * gap, label, 4, Fitting(labelFont, Channels[i], barWidth + 2 * gap, scale), Channels[i]); // 4: centred
        }
        if (labels.Routing.Length > 0)
            Line(left + padding, top + height - padding - label, width - 2 * padding, label, 4, Fitting(labelFont, labels.Routing, width - 2 * padding, scale), Plain(labels.Routing));
        return sb.ToString();
    }

    private const double CharWidth = 0.66; // a character of Unispace is 0.65 of the font's height wide

    /// <summary>Live Meter's text size, a little smaller if the text would not fit (RTSS's font is wider).</summary>
    private static double Fitting(double wanted, string text, int width, double scale) => Math.Min(wanted, width / (text.Length * CharWidth * scale));

    /// <summary>The speaker setup always stays; only a long device name is shortened, as in Live Meter.</summary>
    internal static string Header(Labels labels, double characters)
    {
        var setup = labels.Setup.Length > 0 ? " - " + labels.Setup : "";
        var room = Math.Max(4, (int)characters - setup.Length);
        return Shorten(Plain(labels.Device), room) + setup;
    }

    private static string Shorten(string text, double characters)
    {
        var room = Math.Max(4, (int)characters);
        return text.Length <= room ? text : text[..(room - 3)].TrimEnd(' ', '(') + "...";
    }

    /// <summary>A device name must not become a tag, and RTSS draws only the ASCII letters: "Kopfhörer" is "Kopfhoerer".</summary>
    internal static string Plain(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text)
            sb.Append(c switch { 'ä' => "ae", 'ö' => "oe", 'ü' => "ue", 'Ä' => "Ae", 'Ö' => "Oe", 'Ü' => "Ue", 'ß' => "ss", _ => c.ToString() });
        // Accents come off (é is e); what is left besides ASCII is not drawn.
        return new string(sb.ToString().Normalize(NormalizationForm.FormD).Where(c => c is >= ' ' and <= '~' and not ('<' or '>' or '%')).ToArray());
    }

    private const int FirstLayer = 64;   // RTSS shares its layers (0 to 255) between all programs: the ones below belong to the overlays (checked in the build)
    private const int Samples = 512;     // as many as the Overlay editor gives its graphs
    private const int ObjectSize = 20 + 16 + Samples * 4;

    /// <summary>One moving bar: a bar-style graph over its whole layer, all samples at the present height.</summary>
    internal static byte[] Objects(int[] heights)
    {
        var bytes = new byte[8 * ObjectSize];
        for (var i = 0; i < 8; i++)
        {
            var at = bytes.AsSpan(i * ObjectSize, ObjectSize);
            var head = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(at);
            head[0] = 0x47523030;                     // 'GR00'
            head[1] = ObjectSize;
            head[2] = 0; head[3] = 0; head[4] = 0;    // width and height 0: the whole layer; no margin
            head[5] = 8 | 32;                         // bar, vertical (from the bottom up)
            var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(at);
            values[6] = 0f; values[7] = 100f;         // range
            head[8] = Samples;
            values.Slice(9, Samples).Fill(heights[i]);
        }
        return bytes;
    }

    // ---------- RTSS's shared memory (RTSSSharedMemory.h in its SDK) ----------

    private const int SlotOwner = 256, SlotText = 512, SlotBuffer = 512 + 4096, SlotBufferSize = 262144;
    private const int AppResolutionX = 9224; // width of the game's picture, version 2.20 and newer

    private static bool Write(Target target, Style style, Labels labels, int[] bars, ref string? lastText)
    {
        using var map = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.ReadWrite);
        using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
        if (view.ReadUInt32(0) != 0x52545353 || view.ReadUInt32(4) < 0x0002000e) return false;
        var width = PictureWidth(view, target);
        if (width <= 0) return false; // RTSS is not in the game (yet)
        var slot = Slot(view, claim: true);
        if (slot < 0) { Log.Once("rtss-meter", "[overlay] RTSS live meter: no free slot in RTSS's overlay"); return false; }

        var scale = Scale(target.Window, width);
        var text = Text(style, labels, width, scale, target.Size);
        if (text != lastText) Log.Info($"[overlay] RTSS live meter drawn: picture {width} px wide, scale {scale:0.##}, size {target.Size + 1}, {labels.Device} {labels.Setup}, {text.Length} characters");
        var textBytes = new byte[4096];
        Encoding.Latin1.GetBytes(text, 0, Math.Min(text.Length, 4095), textBytes, 0);
        var objects = Objects(bars);

        // RTSS locks its overlay while a game draws it; after 100 ms the lock was left behind by a crashed program.
        if (!Lock(view)) return false;
        try
        {
            view.WriteArray(slot + SlotBuffer, objects, 0, objects.Length);
            view.WriteArray(slot + SlotText, textBytes, 0, textBytes.Length);
        }
        finally { view.Write(36, 0u); }
        view.Write(32, view.ReadUInt32(32) + 1); // draw anew
        lastText = text;
        return true;
    }

    private static unsafe bool Lock(MemoryMappedViewAccessor view)
    {
        byte* p = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        try
        {
            ref var busy = ref *(int*)(p + view.PointerOffset + 36);
            var since = Environment.TickCount64;
            while ((Interlocked.Or(ref busy, 1) & 1) != 0)
            {
                if (Environment.TickCount64 - since > 100) return true;
                Thread.Yield();
            }
            return true;
        }
        finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
    }

    /// <summary>Sidebar's slot; the first one belongs to MSI Afterburner. -1: none (free).</summary>
    private static long Slot(MemoryMappedViewAccessor view, bool claim)
    {
        long size = view.ReadUInt32(20), offset = view.ReadUInt32(24), count = view.ReadUInt32(28);
        if (size < SlotBuffer + SlotBufferSize) return -1;
        long free = -1;
        for (long i = 1; i < count; i++)
        {
            var at = offset + i * size;
            var owner = ReadText(view, at + SlotOwner);
            if (owner == Owner) return at;
            if (owner.Length == 0 && free < 0) free = at;
        }
        if (!claim || free < 0) return -1;
        var name = Encoding.Latin1.GetBytes(Owner + "\0");
        view.WriteArray(free + SlotOwner, name, 0, name.Length);
        return free;
    }

    private static int PictureWidth(MemoryMappedViewAccessor view, Target target)
    {
        long size = view.ReadUInt32(8), offset = view.ReadUInt32(12), count = view.ReadUInt32(16);
        for (long i = 0; i < count; i++)
        {
            var at = offset + i * size;
            if (view.ReadUInt32(at) != target.Pid) continue;
            var width = view.ReadUInt32(4) >= 0x00020014 && size > AppResolutionX + 8 ? view.ReadInt32(at + AppResolutionX) : 0;
            if (width is > 0 and < 32768) return width;
            // Older RTSS: the size of the game's window.
            using var p = Process.GetProcessById((int)target.Pid);
            return Native.GetClientRect(p.MainWindowHandle, out var r) ? r.Right - r.Left : 0;
        }
        return 0;
    }

    /// <summary>
    /// The size for the game's screen (PanelScale), as Live Meter's window has it. A game that draws fewer pixels than the
    /// screen has is enlarged with everything in it, so the meter is made smaller by as much.
    /// </summary>
    private static double Scale(IntPtr window, int pictureWidth)
    {
        var monitor = Native.MonitorOf(window);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        var density = Native.GetDpiForMonitor(monitor, 2 /* MDT_RAW_DPI */, out var x, out var y) == 0 ? Math.Sqrt((double)x * y) : 0;
        var known = Native.GetMonitorInfo(monitor, ref info);
        var screen = known ? info.rcMonitor.Right - info.rcMonitor.Left : 0;
        var size = known ? PanelScale.ForMeter(screen, info.rcMonitor.Bottom - info.rcMonitor.Top, density) : 1;
        // Only full screen pictures are enlarged; in a window the picture is as large as the window.
        Native.GetClientRect(window, out var client);
        var full = screen > 0 && client.Right - client.Left >= screen - 2;
        return Math.Clamp(size * (full ? (double)pictureWidth / screen : 1), 0.5, 4);
    }

    private static void Clear()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.ReadWrite);
            using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            if (view.ReadUInt32(0) != 0x52545353) return;
            var slot = Slot(view, claim: false);
            if (slot < 0) return;
            var empty = new byte[SlotBuffer + 8 * ObjectSize];
            if (!Lock(view)) return;
            try { view.WriteArray(slot, empty, 0, empty.Length); }
            finally { view.Write(36, 0u); }
            view.Write(32, view.ReadUInt32(32) + 1);
        }
        catch (FileNotFoundException) { }
        catch (Exception ex) { Log.Error("[overlay] RTSS live meter could not be removed", ex); }
    }

    private static string ReadText(MemoryMappedViewAccessor view, long at)
    {
        var bytes = new byte[64];
        view.ReadArray(at, bytes, 0, bytes.Length);
        var end = Array.IndexOf(bytes, (byte)0);
        return Encoding.Latin1.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }

    public void Dispose()
    {
        _end = true;
        _wake.Set();
        _thread?.Join(1000);
    }
}
