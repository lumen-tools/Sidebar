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

    /// <summary>The device (endpoint) format: sample rate and bit depth as set in the Windows sound settings.</summary>
    public static (int Rate, int Bits)? GetDeviceFormat(string deviceId)
    {
        var pc = Create();
        if (pc.GetDeviceFormat(deviceId, false, out var ptr) != 0 || ptr == IntPtr.Zero) return null;
        try
        {
            var rate = Marshal.ReadInt32(ptr, 4);
            int bits = Marshal.ReadInt16(ptr, 14);
            if ((ushort)Marshal.ReadInt16(ptr, 0) == 0xFFFE && Marshal.ReadInt16(ptr, 16) >= 22)
            {
                var valid = Marshal.ReadInt16(ptr, 18);
                if (valid > 0) bits = valid;
            }
            return (rate, bits);
        }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    /// <summary>Sets a playback device's format (PCM, or 32-bit float when bits is 32 and isFloat).</summary>
    public static bool SetFormat(string deviceId, int channels, uint mask, int sampleRate, int bits)
    {
        var pc = Create();
        var container = bits == 24 ? 24 : bits;
        var fmt = new WaveFormatExtensible
        {
            wFormatTag = 0xFFFE,
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)sampleRate,
            wBitsPerSample = (ushort)container,
            nBlockAlign = (ushort)(channels * container / 8),
            nAvgBytesPerSec = (uint)(sampleRate * channels * container / 8),
            cbSize = 22,
            wValidBitsPerSample = (ushort)bits,
            dwChannelMask = mask,
            SubFormat = PcmSubFormat,
        };
        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatExtensible>());
        try
        {
            Marshal.StructureToPtr(fmt, ptr, false);
            var hr = pc.SetDeviceFormat(deviceId, ptr, ptr);
            Log.Info($"[surround] format {channels} ch, {sampleRate} Hz, {bits} bit: 0x{hr:X}");
            return hr == 0;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    /// <summary>Sets the speaker layout of a playback device, keeping its sample rate and bit depth.</summary>
    public static bool SetSpeakerLayout(string deviceId, int channels, uint mask, int sampleRate)
    {
        var bitsNow = GetDeviceFormat(deviceId)?.Bits ?? 24;
        var pc = Create();
        var key = new PropertyKey { fmtid = PhysicalSpeakersFmtid, pid = 3 };
        var prop = new PropVariantUInt { vt = 19 /* VT_UI4 */, value = mask };
        var speakers = pc.SetPropertyValue(deviceId, ref key, ref prop);

        var fmt = new WaveFormatExtensible
        {
            wFormatTag = 0xFFFE,
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)sampleRate,
            wBitsPerSample = (ushort)bitsNow,
            nBlockAlign = (ushort)(channels * bitsNow / 8),
            nAvgBytesPerSec = (uint)(sampleRate * channels * bitsNow / 8),
            cbSize = 22,
            wValidBitsPerSample = (ushort)bitsNow,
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
