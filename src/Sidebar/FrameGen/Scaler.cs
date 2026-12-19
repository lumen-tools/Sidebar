// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sidebar.FrameGen;

/// <summary>
/// Draws a frame into the output window and scales it on the way, like Lossless Scaling:
/// LS1 (from the user's Lossless.dll, as in MAKO), AMD FSR 1, NVIDIA NIS, Snapdragon GSR, bicubic, sharp bilinear,
/// bilinear, integer and nearest neighbour. "none" draws the frame 1:1.
/// The open shaders ship with Sidebar, compiled by the build (engines/scaling/*.cso).
/// </summary>
internal sealed class Scaler : IDisposable
{
    public static readonly string[] Methods = ["none", "ls1", "fsr", "nis", "sgsr", "bicubic", "sharpbilinear", "bilinear", "integer", "nearest"];

    private readonly ID3D11Device _d;
    private readonly ID3D11DeviceContext _c;
    private readonly string _method;
    private readonly float _sharpness; // 0..1
    private readonly Format _imageFormat; // 8-bit, or 16-bit float for HDR
    private readonly List<IDisposable> _owned = [];

    private readonly ID3D11VertexShader _vs;
    private readonly Dictionary<string, ID3D11PixelShader> _ps = [];
    private readonly ID3D11SamplerState _point, _linear;
    private readonly ID3D11Buffer _blitCb;

    // Compute methods
    private readonly ID3D11ComputeShader? _easu, _rcas, _nis;
    private readonly ID3D11ShaderResourceView? _nisScale, _nisUsm;
    private readonly ID3D11ComputeShader? _ls1Stage1, _ls1Stage2, _ls1Stage3, _ls1Recon;
    private readonly bool _ls1Performance;
    private ID3D11Buffer? _computeCb;

    // Scratch images, made for the current source and output size.
    private (int sw, int sh, int dw, int dh) _size;
    private Img? _a, _b, _feature, _ls1A, _ls1B;

    public string Method => _method;

    public Scaler(ID3D11Device device, string method, float sharpness, string? losslessDll, bool ls1Performance, bool hdr = false)
    {
        _imageFormat = hdr ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
        _d = device;
        _c = device.ImmediateContext;
        _method = Methods.Contains(method) ? method : "none";
        _sharpness = Math.Clamp(sharpness, 0f, 1f);

        _vs = Own(_d.CreateVertexShader(Cso("blit_vs")));
        foreach (var name in new[] { "point", "linear", "bicubic", "sharp_bilinear" })
            _ps[name] = Own(_d.CreatePixelShader(Cso("blit_" + name)));
        _ps["sgsr"] = Own(_d.CreatePixelShader(Cso("sgsr")));
        _point = Own(Sampler(Filter.MinMagMipPoint));
        _linear = Own(Sampler(Filter.MinMagMipLinear));
        _blitCb = Own(_d.CreateBuffer(new BufferDescription(32, BindFlags.ConstantBuffer, ResourceUsage.Default)));

        switch (_method)
        {
            case "fsr":
                _easu = Own(_d.CreateComputeShader(Cso("fsr_easu")));
                _rcas = Own(_d.CreateComputeShader(Cso("fsr_rcas")));
                break;
            case "nis":
                _nis = Own(_d.CreateComputeShader(Cso("nis")));
                _nisScale = CoefTexture(NisCoefficients.Scale);
                _nisUsm = CoefTexture(NisCoefficients.Usm);
                break;
            case "ls1":
                if (losslessDll is null) throw new InvalidOperationException("LS1 needs Lossless Scaling");
                _ls1Performance = ls1Performance;
                var level = (int)Math.Round(_sharpness * 4);
                var shaders = LsfgShaders.LoadLs1(losslessDll, ls1Performance, level);
                _ls1Recon = Own(_d.CreateComputeShader(shaders[146]));
                if (ls1Performance) _ls1Stage1 = Own(_d.CreateComputeShader(shaders[141 + level]));
                else
                {
                    var first = 147 + level * 3;
                    _ls1Stage1 = Own(_d.CreateComputeShader(shaders[first]));
                    _ls1Stage2 = Own(_d.CreateComputeShader(shaders[first + 1]));
                    _ls1Stage3 = Own(_d.CreateComputeShader(shaders[first + 2]));
                }
                break;
        }
    }

    /// <summary>Draws <paramref name="src"/> (sw × sh) into the viewport of the render target.</summary>
    public void Draw(ID3D11ShaderResourceView src, int sw, int sh, ID3D11RenderTargetView rtv, int x, int y, int dw, int dh)
    {
        var upscaling = dw > sw || dh > sh;
        var pixel = src;
        int pw = sw, ph = sh; // size of the image the pixel shader draws from
        string ps;
        switch (_method)
        {
            case "fsr" when upscaling:
                Prepare(sw, sh, dw, dh);
                Compute(_easu!, [src], _a!, new Vector4(sw, sh, dw, dh), Vector4.Zero, dw, dh);
                // Sharpness 1 → 0 stops (strongest), 0 → 2 stops.
                Compute(_rcas!, [_a!.Srv], _b!, new Vector4(dw, dh, dw, dh), new Vector4(2f * (1f - _sharpness), 0, 0, 0), dw, dh);
                pixel = _b!.Srv;
                (pw, ph) = (dw, dh);
                ps = "point";
                break;
            case "nis" when upscaling:
            {
                // NIS scales by up to 2×; anything above is finished with bilinear.
                int nw = Math.Min(dw, sw * 2), nh = Math.Min(dh, sh * 2);
                Prepare(sw, sh, nw, nh);
                RunNis(src, sw, sh, nw, nh);
                pixel = _a!.Srv;
                (pw, ph) = (nw, nh);
                ps = nw == dw && nh == dh ? "point" : "linear";
                break;
            }
            case "ls1" when upscaling:
                Prepare(sw, sh, dw, dh);
                RunLs1(src, sw, sh, dw, dh);
                pixel = _a!.Srv;
                (pw, ph) = (dw, dh);
                ps = "point";
                break;
            case "sgsr" when upscaling: ps = "sgsr"; break;
            case "bicubic": ps = "bicubic"; break;
            case "sharpbilinear": ps = "sharp_bilinear"; break;
            case "bilinear": ps = "linear"; break;
            case "integer": case "nearest": case "none": ps = "point"; break;
            default: ps = "linear"; break; // a scaler that only upscales, when the output is not larger
        }

        var prescale = MathF.Floor(MathF.Min(dw / (float)Math.Max(1, sw), dh / (float)Math.Max(1, sh)));
        var cb = new BlitConstants
        {
            Src = new Vector4(pw, ph, 1f / pw, 1f / ph),
            Dst = new Vector4(dw, dh, _sharpness, prescale),
        };
        _c.UpdateSubresource(cb, _blitCb);
        _c.OMSetRenderTargets(rtv);
        _c.RSSetViewport(new Viewport(x, y, dw, dh));
        _c.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _c.VSSetShader(_vs);
        _c.PSSetShader(_ps[ps]);
        _c.PSSetConstantBuffer(0, _blitCb);
        _c.PSSetShaderResource(0, pixel);
        _c.PSSetSamplers(0, [_point, _linear]);
        _c.Draw(3, 0);
        _c.PSSetShaderResource(0, null!);
    }

    private void Prepare(int sw, int sh, int dw, int dh)
    {
        if (_size == (sw, sh, dw, dh) && _a is not null) return;
        foreach (var i in new[] { _a, _b, _feature, _ls1A, _ls1B }) i?.Dispose();
        _computeCb?.Dispose();
        _size = (sw, sh, dw, dh);
        _a = new Img(_d, dw, dh, _imageFormat);
        _b = _method == "fsr" ? new Img(_d, dw, dh, _imageFormat) : null;
        _feature = _ls1Recon is not null ? new Img(_d, sw * 2, sh * 2, Format.R8_SNorm) : null;
        _ls1A = _ls1Recon is not null && !_ls1Performance ? new Img(_d, sw, sh, _imageFormat) : null;
        _ls1B = _ls1Recon is not null && !_ls1Performance ? new Img(_d, sw, sh, _imageFormat) : null;
        _computeCb = _d.CreateBuffer(new BufferDescription(128, BindFlags.ConstantBuffer, ResourceUsage.Default));
    }

    private void Compute(ID3D11ComputeShader shader, ID3D11ShaderResourceView[] srv, Img output, Vector4 a, Vector4 b, int w, int h, int group = 8)
    {
        var data = new float[32];
        data[0] = a.X; data[1] = a.Y; data[2] = a.Z; data[3] = a.W;
        data[4] = b.X; data[5] = b.Y; data[6] = b.Z; data[7] = b.W;
        _c.UpdateSubresource(data, _computeCb!);
        Dispatch(shader, srv, output.Uav!, (uint)((w + group - 1) / group), (uint)((h + group - 1) / group));
    }

    /// <summary>Samplers: s0 point and s1 linear (FSR, SGSR); NIS and LS1 read a linear sampler in s0.</summary>
    private void Dispatch(ID3D11ComputeShader shader, ID3D11ShaderResourceView[] srv, ID3D11UnorderedAccessView uav, uint gx, uint gy, bool linearFirst = false)
    {
        _c.CSSetShader(shader);
        _c.CSSetShaderResources(0, srv);
        _c.CSSetUnorderedAccessView(0, uav);
        _c.CSSetSamplers(0, linearFirst ? [_linear, _linear] : [_point, _linear]);
        _c.CSSetConstantBuffer(0, _computeCb);
        _c.Dispatch(gx, gy, 1);
        _c.CSSetUnorderedAccessView(0, null!);
        _c.CSSetShaderResources(0, new ID3D11ShaderResourceView[srv.Length]);
    }

    // ---------- NIS ----------

    private void RunNis(ID3D11ShaderResourceView src, int sw, int sh, int dw, int dh)
    {
        // NVScalerUpdateConfig (NIS_Config.h, MIT), SDR.
        var slider = _sharpness - 0.5f;
        float maxScale = slider >= 0 ? 1.25f : 1.75f, minScale = slider >= 0 ? 1.25f : 1.0f, limitScale = slider >= 0 ? 1.25f : 1.0f;
        float detectRatio = 2 * 1127f / 1024f, detectThres = 64f / 1024f, minContrast = 2f, maxContrast = 10f;
        float sharpStartY = 0.45f, sharpEndY = 0.9f;
        var strengthMin = Math.Max(0f, 0.4f + slider * minScale * 1.2f);
        var strengthMax = 1.6f + slider * maxScale * 1.8f;
        var limitMin = Math.Max(0.1f, 0.14f + slider * limitScale * 0.32f);
        var limitMax = 0.5f + slider * limitScale * 0.6f;

        var buffer = new byte[128];
        var f = MemoryMarshal.Cast<byte, float>(buffer.AsSpan());
        var u = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan());
        f[0] = detectRatio; f[1] = detectThres; f[2] = minContrast; f[3] = 1f / (maxContrast - minContrast);
        f[4] = 1f; f[5] = 1f / 255f; f[6] = sharpStartY; f[7] = 1f / (sharpEndY - sharpStartY);
        f[8] = strengthMin; f[9] = strengthMax - strengthMin; f[10] = limitMin; f[11] = limitMax - limitMin;
        f[12] = sw / (float)dw; f[13] = sh / (float)dh;
        f[14] = 1f / dw; f[15] = 1f / dh; f[16] = 1f / sw; f[17] = 1f / sh;
        u[18] = 0; u[19] = 0; u[20] = (uint)sw; u[21] = (uint)sh;
        u[22] = 0; u[23] = 0; u[24] = (uint)dw; u[25] = (uint)dh;
        _c.UpdateSubresource(buffer, _computeCb!);
        Dispatch(_nis!, [src, _nisScale!, _nisUsm!], _a!.Uav!, (uint)((dw + 31) / 32), (uint)((dh + 23) / 24), linearFirst: true);
    }

    private ID3D11ShaderResourceView CoefTexture(float[] values)
    {
        var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            var texture = Own(_d.CreateTexture2D(new Texture2DDescription
            {
                Width = 2, Height = 64, MipLevels = 1, ArraySize = 1, Format = Format.R32G32B32A32_Float,
                SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Immutable, BindFlags = BindFlags.ShaderResource,
            }, new SubresourceData(handle.AddrOfPinnedObject(), 2 * 16)));
            return Own(_d.CreateShaderResourceView(texture));
        }
        finally { handle.Free(); }
    }

    // ---------- LS1 (as in MAKO's Ls1Pipeline) ----------

    private void RunLs1(ID3D11ShaderResourceView src, int sw, int sh, int dw, int dh)
    {
        var p = new uint[12] { (uint)sw, (uint)sh, (uint)sw, (uint)sh, 0, 0, 0, 0, (uint)dw, (uint)dh, 0, 0 };
        _c.UpdateSubresource(p, _computeCb!);
        uint G(int v) => (uint)((v + 15) / 16);
        if (_ls1Performance)
            Dispatch(_ls1Stage1!, [src], _feature!.Uav!, G(sw), G(sh));
        else
        {
            Dispatch(_ls1Stage1!, [src], _ls1A!.Uav!, G(sw), G(sh));
            Dispatch(_ls1Stage2!, [_ls1A!.Srv], _ls1B!.Uav!, G(sw), G(sh));
            Dispatch(_ls1Stage3!, [_ls1B!.Srv], _feature!.Uav!, G(sw), G(sh));
        }
        // Reconstruction: t0 = feature image, t1 = source, sampler s0 (linear, clamp).
        _c.CSSetShader(_ls1Recon!);
        _c.CSSetShaderResources(0, [_feature!.Srv, src]);
        _c.CSSetUnorderedAccessView(0, _a!.Uav!);
        _c.CSSetSampler(0, _linear);
        _c.CSSetConstantBuffer(0, _computeCb);
        _c.Dispatch(G(dw), G(dh), 1);
        _c.CSSetUnorderedAccessView(0, null!);
        _c.CSSetShaderResources(0, new ID3D11ShaderResourceView[2]);
    }

    // ---------- helpers ----------

    private ID3D11SamplerState Sampler(Filter filter) => _d.CreateSamplerState(new SamplerDescription
    {
        Filter = filter,
        AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
        ComparisonFunc = ComparisonFunction.Never, MaxAnisotropy = 1, MaxLOD = float.MaxValue,
    });

    private static byte[] Cso(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "engines", "scaling", name + ".cso");
        if (!File.Exists(path)) throw new FileNotFoundException($"scaling shader {name}.cso is missing", path);
        return File.ReadAllBytes(path);
    }

    private T Own<T>(T item) where T : IDisposable { _owned.Add(item); return item; }

    public void Dispose()
    {
        foreach (var i in new[] { _a, _b, _feature, _ls1A, _ls1B }) i?.Dispose();
        _computeCb?.Dispose();
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlitConstants { public Vector4 Src, Dst; }
}
