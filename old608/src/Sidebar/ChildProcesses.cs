using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sidebar;

/// <summary>
/// Every program Sidebar starts (RTSS, LT MangoHud, WinGlass, HWiNFO, the frame generation engine) goes into one
/// Windows job that ends with Sidebar: however Sidebar ends (quit, crash, killed, uninstalled), Windows ends them and
/// everything they started themselves (RTSS's RTSSHooksLoader, which otherwise kept loading the copy's hooks into
/// every program, so that the desktop RTSS showed no overlay in any game).
/// </summary>
internal static class ChildProcesses
{
    private static readonly IntPtr Job = CreateJob();

    private static IntPtr CreateJob()
    {
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size))
                    Log.Error($"[children] job could not be set up (error {Marshal.GetLastWin32Error()})");
            }
            finally { Marshal.FreeHGlobal(ptr); }
            return job; // kept open for Sidebar's whole life; Windows closes it when Sidebar ends
        }
        catch (Exception ex)
        {
            Log.Error("[children] job could not be created", ex);
            return IntPtr.Zero;
        }
    }

    /// <summary>Ties a started program (and what it starts) to Sidebar's life.</summary>
    public static void Add(Process? process, string name)
    {
        if (process is null || Job == IntPtr.Zero) return;
        try
        {
            if (!AssignProcessToJobObject(Job, process.Handle))
                Log.Error($"[children] {name} could not be tied to Sidebar (error {Marshal.GetLastWin32Error()}); it is ended on quit only");
        }
        catch (Exception ex) { Log.Error($"[children] {name} could not be tied to Sidebar", ex); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
