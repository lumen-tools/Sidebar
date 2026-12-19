// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sidebar.FrameGen;

/// <summary>
/// The window the frames are shown in: borderless, topmost, click-through (mouse, keyboard and controller go to the
/// game), never in the taskbar or Alt+Tab, covering the game's monitor like Lossless Scaling's window. It sits below
/// the LT MangoHud overlay. Drawing goes through DirectComposition, which is what allows a click-through window.
/// </summary>
internal sealed class Presenter : IDisposable
{
    private const string ClassName = "SidebarFrameGen";
    private readonly ID3D11Device _d;
    private readonly ID3D11DeviceContext _c;
    private readonly IntPtr _hwnd;
    private readonly WndProc _proc; // kept alive for the window's lifetime
    private readonly IDCompositionDevice _dcomp;
    private readonly IDCompositionTarget _target;
    private readonly IDCompositionVisual _visual;
    private IDXGISwapChain1 _swap;
    private ID3D11RenderTargetView _rtv;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11SamplerState _sampler;
    private RECT _monitor;

    public Presenter(ID3D11Device device, IntPtr gameWindow)
    {
        _d = device;
        _c = device.ImmediateContext;
        _monitor = MonitorRect(gameWindow);
        int w = _monitor.Right - _monitor.Left, h = _monitor.Bottom - _monitor.Top;

        _proc = (hwnd, msg, wp, lp) => msg == 0x0084 /* WM_NCHITTEST */ ? new IntPtr(-1) /* HTTRANSPARENT */ : DefWindowProcW(hwnd, msg, wp, lp);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = ClassName,
        };
        RegisterClassExW(ref wc);
        const uint exStyle = 0x00200000 /* NOREDIRECTIONBITMAP */ | 0x8 /* TOPMOST */ | 0x80000 /* LAYERED */ |
                             0x20 /* TRANSPARENT */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */;
        _hwnd = CreateWindowExW(exStyle, ClassName, "Sidebar Frame Generation", 0x80000000 /* POPUP */,
            _monitor.Left, _monitor.Top, w, h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("frame generation window could not be created");
        SetLayeredWindowAttributes(_hwnd, 0, 255, 2 /* LWA_ALPHA */);

        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        _swap = factory.CreateSwapChainForComposition(device, new SwapChainDescription1
        {
            Width = (uint)w, Height = (uint)h, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2, Scaling = Scaling.Stretch, SwapEffect = SwapEffect.FlipSequential, AlphaMode = AlphaMode.Ignore,
        });
        _rtv = CreateRtv();

        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcomp.CreateTargetForHwnd(_hwnd, true, out _target).CheckError();
        _visual = _dcomp.CreateVisual();
        _visual.SetContent(_swap);
        _target.SetRoot(_visual);
        _dcomp.Commit();

        // A full-screen triangle that copies a texture into a rectangle of the window.
        const string hlsl = @"
Texture2D tex : register(t0); SamplerState smp : register(s0);
struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
V vs(uint id : SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2); o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1); return o; }
float4 ps(V i) : SV_Target { return float4(tex.Sample(smp, i.uv).rgb, 1); }";
        _vs = device.CreateVertexShader(Compiler.Compile(hlsl, "vs", "blit", "vs_5_0").Span);
        _ps = device.CreatePixelShader(Compiler.Compile(hlsl, "ps", "blit", "ps_5_0").Span);
        _sampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never, MaxAnisotropy = 1, MaxLOD = float.MaxValue,
        });

        ShowWindow(_hwnd, 4 /* SW_SHOWNOACTIVATE */);
        KeepBelowOverlay();
    }

    private ID3D11RenderTargetView CreateRtv()
    {
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        return _d.CreateRenderTargetView(back);
    }

    /// <summary>Stays topmost but below the LT MangoHud overlay, so the numbers are drawn above the frames.</summary>
    public void KeepBelowOverlay()
    {
        var overlay = FindWindowW("MangoHudOverlay", null);
        SetWindowPos(_hwnd, overlay != IntPtr.Zero ? overlay : new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
            0x0001 | 0x0002 | 0x0010 /* NOSIZE | NOMOVE | NOACTIVATE */);
    }

    /// <summary>Follows the game to another monitor or resolution.</summary>
    public void Track(IntPtr gameWindow)
    {
        var m = MonitorRect(gameWindow);
        if (m.Left == _monitor.Left && m.Top == _monitor.Top && m.Right == _monitor.Right && m.Bottom == _monitor.Bottom) return;
        _monitor = m;
        int w = m.Right - m.Left, h = m.Bottom - m.Top;
        SetWindowPos(_hwnd, IntPtr.Zero, m.Left, m.Top, w, h, 0x0004 | 0x0010 /* NOZORDER | NOACTIVATE */);
        _rtv.Dispose();
        _swap.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _rtv = CreateRtv();
    }

    /// <summary>Draws a frame where the game window is on the monitor (black around a windowed game) and shows it.</summary>
    public void Show(ID3D11ShaderResourceView frame, IntPtr gameWindow)
    {
        var bounds = FrameBounds(gameWindow);
        _c.OMSetRenderTargets(_rtv);
        _c.ClearRenderTargetView(_rtv, new Color4(0, 0, 0, 1));
        _c.RSSetViewport(new Viewport(bounds.Left - _monitor.Left, bounds.Top - _monitor.Top,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top));
        _c.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _c.VSSetShader(_vs);
        _c.PSSetShader(_ps);
        _c.PSSetShaderResource(0, frame);
        _c.PSSetSampler(0, _sampler);
        _c.Draw(3, 0);
        _c.PSSetShaderResource(0, null!);
        _swap.Present(0, PresentFlags.None);
    }

    /// <summary>Keeps the window responsive (it never takes input, but Windows still sends it messages).</summary>
    public static void Pump()
    {
        while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1 /* PM_REMOVE */))
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private static RECT MonitorRect(IntPtr window)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfoW(MonitorFromWindow(window, 2), ref info);
        return info.rcMonitor;
    }

    /// <summary>The window's visible bounds without the invisible resize border: the area Windows Graphics Capture returns.</summary>
    private static RECT FrameBounds(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) == 0) return r;
        GetWindowRect(window, out r);
        return r;
    }

    public void Dispose()
    {
        _rtv.Dispose();
        _visual.Dispose();
        _target.Dispose();
        _dcomp.Dispose();
        _swap.Dispose();
        _vs.Dispose();
        _ps.Dispose();
        _sampler.Dispose();
        DestroyWindow(_hwnd);
    }

    // ---------- Win32 ----------
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string? name);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr mon, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
}
