using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Sidebar;

/// <summary>
/// Ends the connection a launcher has to a controller it opened before Sidebar could hide it. Only to that one device: the
/// launcher finds it gone, as if it had been plugged out, and sees the virtual one. Windows' own programs and the running
/// game are never touched.
/// </summary>
internal static class Handles
{
    /// <summary>
    /// Which of these programs have one of these devices open; with close, that is ended. Never asked about a game.
    /// </summary>
    public static List<string> At(IReadOnlyCollection<string> paths, IReadOnlyCollection<uint> programs, bool close)
    {
        var found = new List<string>();
        if (programs.Count == 0) return found;
        var mine = paths.Select(p => CreateFileW(p, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)).Where(h => !h.IsInvalid).ToList();
        try
        {
            var wanted = mine.Select(h => NameOf(h.DangerousGetHandle(), 1500)).Where(n => n is { Length: > 0 }).ToHashSet();
            if (wanted.Count == 0) return found;
            var all = All();
            var own = (uint)Environment.ProcessId;
            var first = mine[0].DangerousGetHandle();
            var type = all.FirstOrDefault(h => h.Pid == own && h.Handle == first).Type;
            if (type == 0) return found;
            foreach (var program in all.Where(h => h.Type == type && programs.Contains(h.Pid)).GroupBy(h => h.Pid))
            {
                var name = System.IO.Path.GetFileName(Native.GetProcessPath(program.Key)) ?? "?";
                var process = OpenProcess(0x0040 /* duplicate handles */, false, program.Key);
                if (process == IntPtr.Zero) { found.Add(name + " (does not allow it)"); continue; }
                try
                {
                    foreach (var h in program)
                    {
                        if (!DuplicateHandle(process, h.Handle, GetCurrentProcess(), out var copy, 0, false, 2 /* same access */)) continue;
                        string? its;
                        try { its = NameOf(copy); } finally { CloseHandle(copy); }
                        if (its is null || !wanted.Contains(its)) continue;
                        if (close && DuplicateHandle(process, h.Handle, GetCurrentProcess(), out var last, 0, false, 1 | 2 /* closes the source */)) CloseHandle(last);
                        if (!found.Contains(name)) found.Add(name);
                    }
                }
                finally { CloseHandle(process); }
            }
        }
        finally { foreach (var h in mine) h.Dispose(); }
        return found;
    }

    // Asking for the name of a pipe that somebody waits at does not come back: asked on a thread that may be left behind.
    internal static string? NameOf(IntPtr handle, int patience = 100)
    {
        string? name = null;
        var thread = new Thread(() =>
        {
            var buffer = Marshal.AllocHGlobal(2048);
            if (NtQueryObject(handle, 1 /* name */, buffer, 2048, out _) == 0)
            {
                var length = (ushort)Marshal.ReadInt16(buffer) / 2;
                var text = Marshal.ReadIntPtr(buffer, 8);
                if (text != IntPtr.Zero && length > 0) name = Marshal.PtrToStringUni(text, length);
            }
            Marshal.FreeHGlobal(buffer);
        }, 128 * 1024) { IsBackground = true };
        thread.Start();
        return thread.Join(patience) ? name : null;
    }

    internal static List<(uint Pid, IntPtr Handle, ushort Type)> All()
    {
        for (var size = 4 << 20; size <= 256 << 20; size *= 2)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = NtQuerySystemInformation(64 /* all handles */, buffer, size, out _);
                if (result == unchecked((int)0xC0000004) /* too small */) continue;
                if (result != 0) { Log.Info($"[controller] Windows does not list its handles (0x{result:X8})"); break; }
                var count = Marshal.ReadInt64(buffer);
                var list = new List<(uint, IntPtr, ushort)>((int)count);
                for (long i = 0; i < count; i++)
                {
                    var at = buffer + (nint)(16 + i * 40);
                    list.Add(((uint)Marshal.ReadInt64(at, 8), Marshal.ReadIntPtr(at, 16), (ushort)Marshal.ReadInt16(at, 30)));
                }
                return list;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return new();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint create, uint flags, IntPtr template);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int what, IntPtr buffer, int size, out int needed);
    [DllImport("ntdll.dll")] private static extern int NtQueryObject(IntPtr handle, int what, IntPtr buffer, int size, out int needed);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(IntPtr from, IntPtr handle, IntPtr to, out IntPtr copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
