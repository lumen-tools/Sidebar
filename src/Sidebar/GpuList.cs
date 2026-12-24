using Vortice.DXGI;

namespace Sidebar;

/// <summary>
/// The GPUs for "Preferred GPU", shown with the names Windows gives them ("(integrated)" behind an integrated one, a
/// number behind the second of two equal ones). The choice is saved by role ("dedicated", "integrated", "dedicated2"),
/// so it still fits after a new graphics card. Lossless Scaling keeps
/// the choice as a number (PreferredGpuId): 0 = automatic, then 1, 2 … in the order Windows lists the GPUs from the
/// most powerful down (checked on a laptop: 1 = RTX 5070 Ti, 2 = the integrated Intel GPU).
/// </summary>
internal static class GpuList
{
    public sealed record Gpu(string Value, string Label, string Name, int LsId, bool Integrated);

    /// <summary>Integrated GPUs share the system memory and have little or none of their own.</summary>
    private const ulong IntegratedBelow = 1024UL * 1024 * 1024;

    public static List<Gpu> Get()
    {
        var adapters = new List<(string Name, bool Integrated)>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory6>();
            for (uint i = 0; factory.EnumAdapterByGpuPreference(i, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success && adapter is not null; i++)
                using (adapter) Add(adapters, adapter.Description1);
        }
        catch
        {
            // Older Windows: the plain order.
            adapters.Clear();
            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
                    using (adapter) Add(adapters, adapter.Description1);
            }
            catch (Exception ex) { Log.Error("GPU list", ex); }
        }

        var list = new List<Gpu>();
        int d = 0, n = 0;
        for (var i = 0; i < adapters.Count; i++)
        {
            var (name, isIntegrated) = adapters[i];
            string value;
            var same = adapters.Count(a => a.Name == name);
            var label = name.Length == 0 ? $"GPU {i + 1}" : name;
            if (same > 1) label += $" #{adapters.Take(i + 1).Count(a => a.Name == name)}";
            if (isIntegrated) label += " (integrated)";
            if (isIntegrated)
            {
                n++;
                value = n == 1 ? "integrated" : $"integrated{n}";
            }
            else
            {
                d++;
                value = d == 1 ? "dedicated" : $"dedicated{d}";
            }
            list.Add(new Gpu(value, label, name, i + 1, isIntegrated));
        }
        return list;
    }

    private static void Add(List<(string, bool)> adapters, AdapterDescription1 desc)
    {
        if ((desc.Flags & AdapterFlags.Software) != 0) return;
        var name = desc.Description.Trim();
        adapters.Add((name, (ulong)desc.DedicatedVideoMemory < IntegratedBelow));
    }

    /// <summary>Lossless Scaling's PreferredGpuId for a "Preferred GPU" choice: 0 (automatic) when it is not found.
    /// Choices saved by an older Sidebar (the GPU's name) are found by name.</summary>
    public static int LsId(string choice)
    {
        if (string.IsNullOrEmpty(choice)) return 0;
        var gpus = Get();
        return (gpus.FirstOrDefault(g => g.Value == choice)
                ?? gpus.FirstOrDefault(g => string.Equals(g.Name, choice, StringComparison.OrdinalIgnoreCase)))?.LsId ?? 0;
    }
}
