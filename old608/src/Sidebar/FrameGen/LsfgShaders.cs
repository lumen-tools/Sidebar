// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
// The shader contract table follows MAKO Renderer (https://github.com/eugeniosegala/MAKO, GPL-3.0-or-later),
// which descends from lsfg-vk version 2 (GPL-3.0-or-later). Ported to Direct3D 11 for Sidebar by lumen-tools, 2026.
using System.Runtime.InteropServices;

namespace Sidebar.FrameGen;

/// <summary>
/// Reads the LSFG 3.1 compute shaders from the user's own Lossless.dll (Steam). They are Direct3D 11 shaders
/// (DXBC), so they run as they are: nothing is translated, copied to disk or shipped.
/// Every shader is checked against the resources the pipeline binds before it is used.
/// </summary>
internal static class LsfgShaders
{
    /// <summary>Quality-mode shader ids and their (textures, UAVs, constant buffers, samplers).</summary>
    public static readonly IReadOnlyDictionary<int, (int T, int U, int B, int S)> Quality = new Dictionary<int, (int, int, int, int)>
    {
        [255] = (1, 7, 1, 1), [256] = (5, 1, 1, 2),
        [267] = (1, 2, 0, 1), [268] = (2, 2, 0, 1), [269] = (2, 4, 0, 1), [270] = (4, 4, 0, 1),
        [275] = (12, 2, 0, 1), [276] = (2, 2, 0, 1), [277] = (2, 2, 0, 1), [278] = (2, 2, 0, 1), [279] = (2, 6, 1, 1),
        [257] = (9, 3, 1, 2), [259] = (3, 4, 0, 1), [260] = (4, 4, 0, 1), [261] = (4, 4, 0, 1), [262] = (6, 1, 1, 2),
        [263] = (3, 4, 0, 1), [264] = (4, 4, 0, 1), [265] = (4, 4, 0, 1), [266] = (6, 1, 1, 2),
        [258] = (10, 2, 1, 2), [271] = (2, 2, 0, 1), [272] = (2, 2, 0, 1), [273] = (2, 2, 0, 1), [274] = (3, 1, 1, 2),
    };

    /// <summary>
    /// Performance mode: the same graph with half the feature images. Its shaders sit 23 ids after the quality ones;
    /// mipmaps (255) and generation (256) are shared.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, (int T, int U, int B, int S)> Performance = new Dictionary<int, (int, int, int, int)>
    {
        [255] = (1, 7, 1, 1), [256] = (5, 1, 1, 2),
        [267] = (1, 1, 0, 1), [268] = (1, 1, 0, 1), [269] = (1, 2, 0, 1), [270] = (2, 2, 0, 1),
        [275] = (6, 2, 0, 1), [276] = (2, 2, 0, 1), [277] = (2, 2, 0, 1), [278] = (2, 2, 0, 1), [279] = (2, 6, 1, 1),
        [257] = (5, 3, 1, 2), [259] = (3, 2, 0, 1), [260] = (2, 2, 0, 1), [261] = (2, 2, 0, 1), [262] = (4, 1, 1, 2),
        [263] = (3, 2, 0, 1), [264] = (2, 2, 0, 1), [265] = (2, 2, 0, 1), [266] = (4, 1, 1, 2),
        [258] = (6, 1, 1, 2), [271] = (1, 1, 0, 1), [272] = (1, 1, 0, 1), [273] = (1, 1, 0, 1), [274] = (2, 1, 1, 2),
    };

    /// <summary>The resource id of a shader in Lossless.dll.</summary>
    public static int ResourceId(int logicalId, bool performance) =>
        performance && logicalId is not (255 or 256) ? logicalId + 23 : logicalId;

    /// <summary>Loads the shaders of one mode, keyed by their quality-mode (logical) id.</summary>
    public static Dictionary<int, byte[]> Load(string dllPath, bool performance)
    {
        var table = performance ? Performance : Quality;
        var raw = LoadIds(dllPath, table.ToDictionary(kv => ResourceId(kv.Key, performance), kv => kv.Value), "LSFG 3.1");
        return table.Keys.ToDictionary(id => id, id => raw[ResourceId(id, performance)]);
    }

    /// <summary>
    /// LS1 scaling (as in MAKO): sharpness level 0–4 picks one of five models. Performance: one stage (141+level);
    /// quality: three stages (147+3·level …). Both end with the reconstruction (146).
    /// </summary>
    public static Dictionary<int, byte[]> LoadLs1(string dllPath, bool performance, int level)
    {
        level = Math.Clamp(level, 0, 4);
        var table = new Dictionary<int, (int, int, int, int)> { [146] = (2, 1, 1, 1) };
        if (performance) table[141 + level] = (1, 1, 1, 0);
        else
        {
            var first = 147 + level * 3;
            table[first] = (1, 1, 1, 0);
            table[first + 1] = (1, 1, 0, 0);
            table[first + 2] = (1, 1, 1, 0);
        }
        return LoadIds(dllPath, table, "LS1");
    }

    private static Dictionary<int, byte[]> LoadIds(string dllPath, IReadOnlyDictionary<int, (int T, int U, int B, int S)> table, string family)
    {
        const uint LOAD_LIBRARY_AS_DATAFILE = 0x2, LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x20;
        var module = LoadLibraryExW(dllPath, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (module == IntPtr.Zero) throw new InvalidOperationException($"Lossless.dll could not be opened ({Marshal.GetLastWin32Error()})");
        try
        {
            var result = new Dictionary<int, byte[]>();
            foreach (var (id, contract) in table)
            {
                var res = FindResourceW(module, new IntPtr(id), new IntPtr(10 /* RT_RCDATA */));
                if (res == IntPtr.Zero) throw new InvalidOperationException($"Lossless.dll has no shader {id}: this version of Lossless Scaling is not supported yet");
                var size = SizeofResource(module, res);
                var ptr = LockResource(LoadResource(module, res));
                var bytes = new byte[size];
                Marshal.Copy(ptr, bytes, 0, (int)size);

                var found = Bindings(bytes);
                if (found != contract)
                    throw new InvalidOperationException($"Shader {id} of Lossless.dll does not match {family} (expected {contract}, found {found})");
                result[id] = bytes;
            }
            return result;
        }
        finally { FreeLibrary(module); }
    }

    /// <summary>Counts the resources a DXBC shader declares (from its RDEF chunk).</summary>
    public static (int T, int U, int B, int S) Bindings(byte[] d)
    {
        if (d.Length < 32 || d[0] != 'D' || d[1] != 'X' || d[2] != 'B' || d[3] != 'C') throw new InvalidDataException("not a DXBC shader");
        var chunks = BitConverter.ToInt32(d, 28);
        for (var c = 0; c < chunks; c++)
        {
            var o = BitConverter.ToInt32(d, 32 + c * 4);
            if (d[o] != 'R' || d[o + 1] != 'D' || d[o + 2] != 'E' || d[o + 3] != 'F') continue;
            var b = o + 8;
            var count = BitConverter.ToInt32(d, b + 8);
            var offset = BitConverter.ToInt32(d, b + 12);
            var target = BitConverter.ToUInt32(d, b + 16);
            var stride = ((target >> 4) & 0xF) > 5 || (((target >> 4) & 0xF) == 5 && (target & 0xF) >= 1) ? 40 : 32;
            int t = 0, u = 0, cb = 0, s = 0;
            for (var i = 0; i < count; i++)
            {
                var e = b + offset + i * stride;
                var type = BitConverter.ToInt32(d, e + 4);
                var bindCount = BitConverter.ToInt32(d, e + 24);
                switch (type)
                {
                    case 0: cb += bindCount; break;                  // cbuffer
                    case 2: case 1: case 5: case 7: t += bindCount; break;  // textures, buffers
                    case 3: s += bindCount; break;                   // sampler
                    default: u += bindCount; break;                  // UAVs
                }
            }
            return (t, u, cb, s);
        }
        throw new InvalidDataException("DXBC shader without resource definitions");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll")] private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll")] private static extern IntPtr LoadResource(IntPtr module, IntPtr res);
    [DllImport("kernel32.dll")] private static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32.dll")] private static extern uint SizeofResource(IntPtr module, IntPtr res);
}
