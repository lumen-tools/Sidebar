using System.Runtime.InteropServices;

namespace Sidebar.Audio;

/// <summary>
/// Windows' own interface for choosing the default audio device and a device's format, the one the Sound
/// control panel uses. Not documented by Microsoft, but stable since Windows 7 and used by many audio tools.
/// </summary>
internal static class PolicyConfig
{
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, bool def, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, bool def, out long defaultPeriod, out long minPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, IntPtr value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, ref PropVariantUInt value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, bool visible);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient { }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariantUInt
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint value;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatExtensible
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize, wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid PhysicalSpeakersFmtid = new("1da5d803-d492-4edd-8c23-e0c0ffee7f0e");

    public const uint Mask51 = 0x60F;  // FL FR FC LFE SL SR
    public const uint Mask71 = 0x63F;  // FL FR FC LFE BL BR SL SR

    private static IPolicyConfig Create() => (IPolicyConfig)new PolicyConfigClient();

    /// <summary>Makes the device the default for games, media and calls.</summary>
    public static bool SetDefault(string deviceId)
    {
        var pc = Create();
        var ok = true;
        for (var role = 0; role < 3; role++) ok &= pc.SetDefaultEndpoint(deviceId, role) == 0;
        return ok;
    }

    /// <summary>Sets the speaker layout and format of a playback device: 24-bit PCM, which virtual cables accept.</summary>
    public static bool SetSpeakerLayout(string deviceId, int channels, uint mask, int sampleRate)
    {
        var pc = Create();
        var key = new PropertyKey { fmtid = PhysicalSpeakersFmtid, pid = 3 };
        var prop = new PropVariantUInt { vt = 19 /* VT_UI4 */, value = mask };
        var speakers = pc.SetPropertyValue(deviceId, ref key, ref prop);

        var fmt = new WaveFormatExtensible
        {
            wFormatTag = 0xFFFE,
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)sampleRate,
            wBitsPerSample = 24,
            nBlockAlign = (ushort)(channels * 3),
            nAvgBytesPerSec = (uint)(sampleRate * channels * 3),
            cbSize = 22,
            wValidBitsPerSample = 24,
            dwChannelMask = mask,
            SubFormat = PcmSubFormat,
        };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatExtensible>());
        try
        {
            Marshal.StructureToPtr(fmt, ptr, false);
            var format = pc.SetDeviceFormat(deviceId, ptr, ptr);
            Log.Info($"[surround] speaker layout {channels} ch: property 0x{speakers:X}, format 0x{format:X}");
            return format == 0;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }
}
