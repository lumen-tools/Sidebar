using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace Sidebar;

/// <summary>
/// Writes to the log which battery readings Sidebar's HWiNFO reports (name, type, unit, value): the RTSS overlay takes
/// the percent and the remaining time from them, by name and type. A line only when the list changes, for example when
/// the laptop is unplugged and the charge rate appears. It reads only, the same shared memory the overlay reads.
/// </summary>
internal static class HwInfoBattery
{
    public static void Watch(Process process)
    {
        string? last = null;
        try
        {
            while (!process.WaitForExit(10_000))
            {
                var (list, values) = Read();
                if (list == last) continue;
                last = list;
                Log.Info($"[hwinfo] battery readings: {values}");
            }
        }
        catch (Exception ex) { Log.Error("[hwinfo] battery readings could not be read", ex); }
    }

    /// <summary>The readings without their values (to notice a change) and with them.</summary>
    private static (string List, string Values) Read()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(@"Global\HWiNFO_SENS_SM2", MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            long offset = view.ReadUInt32(32), size = view.ReadUInt32(36), count = view.ReadUInt32(40);
            if (size < 292 || count > 100_000 || offset + size * count > view.Capacity) return ("unreadable", "shared memory not readable yet");
            var list = new StringBuilder();
            var values = new StringBuilder();
            for (long i = 0; i < count; i++)
            {
                var at = offset + size * i;
                var name = Text(view, at + 12, 128);
                if (name is not ("Charge Level" or "Charge Rate" or "Remaining Capacity" or "Estimated Remaining Time")) continue;
                var type = view.ReadUInt32(at);
                var draining = name == "Charge Rate" ? (view.ReadDouble(at + 284) < 0 ? "-" : "+") : "";
                list.Append($"{name}/{type}{draining};");
                values.Append(values.Length > 0 ? ", " : "").Append($"{name} {view.ReadDouble(at + 284):0.##} {Text(view, at + 268, 16)} (type {type})");
            }
            return list.Length == 0 ? ("none", $"none among {count} readings") : (list.ToString(), values.ToString());
        }
        catch (System.IO.FileNotFoundException) { return ("no memory", "HWiNFO's shared memory is not there"); }
    }

    private static string Text(MemoryMappedViewAccessor view, long at, int max)
    {
        var bytes = new byte[max];
        view.ReadArray(at, bytes, 0, max);
        var end = Array.IndexOf(bytes, (byte)0);
        return Encoding.Latin1.GetString(bytes, 0, end < 0 ? max : end);
    }
}
