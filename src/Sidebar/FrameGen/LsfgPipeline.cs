// SPDX-License-Identifier: GPL-3.0-or-later
// Direct3D 11 port of the LSFG 3.1 compute pipeline of MAKO Renderer (https://github.com/eugeniosegala/MAKO,
// GPL-3.0-or-later; engine/mako-backend/src/mako.cpp and shaderchains/), which descends from lsfg-vk version 2
// (GPL-3.0-or-later). Ported for Sidebar by lumen-tools, 2026. Quality mode, SDR (8-bit) only.
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sidebar.FrameGen;

/// <summary>A GPU image the shaders read (SRV) and write (UAV).</summary>
internal sealed class Img : IDisposable
{
    public readonly ID3D11Texture2D Texture;
    public readonly ID3D11ShaderResourceView Srv;
    public readonly ID3D11UnorderedAccessView? Uav;
    public readonly ID3D11RenderTargetView? Rtv;
    public readonly int Width, Height;
    public readonly Format Format;

    public Img(ID3D11Device d, int w, int h, Format format, bool uav = true, bool rtv = false)
    {
        Format = format;
        Width = Math.Max(1, w);
        Height = Math.Max(1, h);
        Texture = d.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | (uav ? BindFlags.UnorderedAccess : 0) | (rtv ? BindFlags.RenderTarget : 0),
        });
        Srv = d.CreateShaderResourceView(Texture);
        if (uav) Uav = d.CreateUnorderedAccessView(Texture);
        if (rtv) Rtv = d.CreateRenderTargetView(Texture);
    }

    public void Dispose() { Rtv?.Dispose(); Uav?.Dispose(); Srv.Dispose(); Texture.Dispose(); }
}

/// <summary>One compute dispatch with its bound resources (a "managed shader" in MAKO).</summary>
internal sealed class Pass(ID3D11ComputeShader shader, Img[] srv, Img[] uav, ID3D11SamplerState[] samplers, ID3D11Buffer? cb, int gx, int gy)
{
    public void Run(ID3D11DeviceContext c)
    {
        c.CSSetShader(shader);
        c.CSSetShaderResources(0, srv.Select(i => i.Srv).ToArray());
        c.CSSetUnorderedAccessViews(0, uav.Select(i => i.Uav!).ToArray());
        c.CSSetSamplers(0, samplers);
        if (cb is not null) c.CSSetConstantBuffer(0, cb);
        c.Dispatch((uint)gx, (uint)gy, 1);
        // Unbind, so the next dispatch may read what this one wrote.
        c.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[uav.Length]);
        c.CSSetShaderResources(0, new ID3D11ShaderResourceView[srv.Length]);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct LsfgConstants
{
    public uint InputOffsetX, InputOffsetY, FirstIter, FirstIterS, AdvancedColorKind, HdrSupport;
    public float ResolutionInvScale, Timestamp, UiThreshold;
    public uint Pad0, Pad1, Pad2;
}

/// <summary>
/// The LSFG 3.1 graph: mipmaps of the newest frame, Alpha (per level), Beta (level 0), then for every generated
/// frame Gamma over 7 levels, Delta on the 3 finest, and Generate. Real frames alternate between two source slots;
/// motion history alternates between 3 (level 0) or 2 slots, exactly as in MAKO.
/// </summary>
internal sealed class LsfgPipeline : IDisposable
{
    private readonly int M; // 2 in quality mode, 1 in performance mode (half the feature images)
    private static readonly int[] AlphaHistory = [3, 2, 2, 2, 2, 2, 2];

    private readonly ID3D11DeviceContext _c;
    private readonly List<IDisposable> _owned = [];
    public readonly Img[] Sources = new Img[2];   // B8G8R8A8: the captured frames (slot = frame index % 2)
    public readonly Img[] Outputs;                 // R8G8B8A8: one per generated frame
    private readonly Pass[][] _mipmaps = new Pass[2][];
    private readonly Pass[][] _alpha0 = new Pass[7][];      // 3 stages per level
    private readonly Pass[][] _alpha1 = new Pass[7][];      // one per history slot
    private readonly Pass[] _beta0;                          // one per history slot (3)
    private readonly Pass[] _beta1;                          // 4 stages
    private readonly List<OutputPass> _passes = [];
    private int _frame;

    public int Width { get; }
    public int Height { get; }
    /// <summary>How many frames the next <see cref="Process"/> generates (adaptive mode changes it per frame).</summary>
    public int Generated => _count;
    public int MaxGenerated => Outputs.Length;
    private int _count;
    private ID3D11Buffer[] _outCb = [];
    private float _flow;

    /// <summary>Sets how many frames are generated between two real frames, evenly spaced in time.</summary>
    public void SetGenerated(int count)
    {
        count = Math.Clamp(count, 0, Outputs.Length);
        if (count == _count) return;
        _count = count;
        for (var i = 0; i < count; i++) _c.UpdateSubresource(Constants((i + 1f) / (count + 1f), _flow), _outCb[i]);
    }
    public bool Performance { get; }

    private sealed class OutputPass
    {
        public readonly Pass[][] Gamma0 = new Pass[7][];   // per history slot
        public readonly Pass[][] Gamma1 = new Pass[7][];   // 4 stages
        public readonly Pass[][][] Delta0 = new Pass[3][][]; // per history slot: 2 dispatches
        public readonly Pass[][] Delta1 = new Pass[3][];   // 8 stages
        public readonly Pass[] Generate = new Pass[2];     // per source slot
    }

    /// <summary>The captured frames' format: 8-bit BGRA, or 16-bit float for HDR.</summary>
    public static Format SourceFormat(bool hdr) => hdr ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;

    public LsfgPipeline(ID3D11Device d, ID3D11DeviceContext c, Dictionary<int, byte[]> dxbc, int width, int height, int generated, float flowScale, bool performance, bool hdr = false)
    {
        _c = c;
        M = performance ? 1 : 2;
        Performance = performance;
        Width = width;
        Height = height;
        var flow = 1f / Math.Clamp(flowScale, 0.25f, 1f);
        int fw = (int)(width / flow), fh = (int)(height / flow);

        var cs = dxbc.ToDictionary(kv => kv.Key, kv => Own(d.CreateComputeShader(kv.Value)));
        var bnb = Own(Sampler(d, TextureAddressMode.Border, new Color4(0, 0, 0, 0)));
        var bnw = Own(Sampler(d, TextureAddressMode.Border, new Color4(1, 1, 1, 1)));
        var eab = Own(Sampler(d, TextureAddressMode.Clamp, new Color4(0, 0, 0, 0)));

        var mainCb = Own(ConstantBuffer(d, Constants(0.5f, flow)));
        var outCb = new ID3D11Buffer[generated];
        for (var i = 0; i < generated; i++) outCb[i] = Own(ConstantBuffer(d, Constants((i + 1f) / (generated + 1f), flow)));
        _outCb = outCb;
        _flow = flow;
        _count = generated;

        Img New(int w, int h, Format f = Format.R8G8B8A8_UNorm) => Own(new Img(d, w, h, f));
        var black = Own(new Img(d, 1, 1, Format.R8G8B8A8_UNorm));
        c.ClearUnorderedAccessView(black.Uav!, new Color4(0, 0, 0, 0));

        static int Groups(int v, int add, int shift) => (v + add) >> shift;
        static (int, int) Half(Img i) => ((i.Width + 1) >> 1, (i.Height + 1) >> 1);

        // Sources are only read (and drawn on for the cursor); outputs are written by the generation shader.
        for (var s = 0; s < 2; s++) Sources[s] = Own(new Img(d, width, height, SourceFormat(hdr), uav: false, rtv: true));
        Outputs = new Img[generated];
        for (var i = 0; i < generated; i++) Outputs[i] = New(width, height, hdr ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm);

        // ---- Mipmaps: 7 single-channel levels of the newest frame, at the flow resolution.
        var mips = new Img[7];
        for (var i = 0; i < 7; i++) mips[i] = New(Math.Max(1, fw >> i), Math.Max(1, fh >> i), Format.R8_UNorm);
        for (var s = 0; s < 2; s++)
            _mipmaps[s] = [new Pass(cs[255], [Sources[s]], mips, [bnb], mainCb, Groups(fw, 63, 6), Groups(fh, 63, 6))];

        // ---- Alpha0 per level: half, then quarter resolution features.
        var a0Images = new Img[7][];
        for (var k = 0; k < 7; k++)
        {
            var (hw, hh) = Half(mips[k]);
            int qw = (hw + 1) >> 1, qh = (hh + 1) >> 1;
            var t0 = Enumerable.Range(0, M).Select(_ => New(hw, hh)).ToArray();
            var t1 = Enumerable.Range(0, M).Select(_ => New(hw, hh)).ToArray();
            a0Images[k] = Enumerable.Range(0, 2 * M).Select(_ => New(qw, qh)).ToArray();
            _alpha0[k] =
            [
                new Pass(cs[267], [mips[k]], t0, [bnb], null, Groups(hw, 7, 3), Groups(hh, 7, 3)),
                new Pass(cs[268], t0, t1, [bnb], null, Groups(hw, 7, 3), Groups(hh, 7, 3)),
                new Pass(cs[269], t1, a0Images[k], [bnb], null, Groups(qw, 7, 3), Groups(qh, 7, 3)),
            ];
        }

        // ---- Alpha1 per level: copies the features into the motion history (3 slots at level 0, else 2).
        var history = new Img[7][][];
        for (var k = 0; k < 7; k++)
        {
            int qw = a0Images[k][0].Width, qh = a0Images[k][0].Height;
            history[k] = new Img[AlphaHistory[k]][];
            _alpha1[k] = new Pass[AlphaHistory[k]];
            for (var t = 0; t < AlphaHistory[k]; t++)
            {
                history[k][t] = Enumerable.Range(0, 2 * M).Select(_ => New(qw, qh)).ToArray();
                _alpha1[k][t] = new Pass(cs[270], a0Images[k], history[k][t], [bnb], null, Groups(qw, 7, 3), Groups(qh, 7, 3));
            }
        }

        // ---- Beta0 (level 0, three history slots) and Beta1 (6 single-channel levels).
        int bw = history[0][0][0].Width, bh = history[0][0][0].Height;
        var beta0Images = new[] { New(bw, bh), New(bw, bh) };
        _beta0 = new Pass[3];
        for (var i = 0; i < 3; i++)
        {
            var srv = history[0][(i + 1) % 3].Concat(history[0][(i + 2) % 3]).Concat(history[0][i]).ToArray();
            _beta0[i] = new Pass(cs[275], srv, beta0Images, [bnw], null, Groups(bw, 7, 3), Groups(bh, 7, 3));
        }
        var b1Temp0 = a0Images[0].Take(2).ToArray();   // Alpha0's level-0 features are free again here (MAKO reuses them)
        var b1Temp1 = beta0Images;
        var beta1Images = new Img[6];
        for (var i = 0; i < 6; i++) beta1Images[i] = New(Math.Max(1, bw >> i), Math.Max(1, bh >> i), Format.R8_UNorm);
        _beta1 =
        [
            new Pass(cs[276], beta0Images, b1Temp0, [bnb], null, Groups(bw, 7, 3), Groups(bh, 7, 3)),
            new Pass(cs[277], b1Temp0, b1Temp1, [bnb], null, Groups(bw, 7, 3), Groups(bh, 7, 3)),
            new Pass(cs[278], b1Temp1, b1Temp0, [bnb], null, Groups(bw, 7, 3), Groups(bh, 7, 3)),
            new Pass(cs[279], b1Temp0, beta1Images, [bnb], mainCb, Groups(bw, 31, 5), Groups(bh, 31, 5)),
        ];

        // ---- Per generated frame: Gamma (7 levels, coarse to fine), Delta (3 finest), Generate.
        // The scratch images are shared between generated frames, which run one after another.
        var g0Images = new Img[7][];
        var g1Temp0 = new Img[7][];
        var g1Image = new Img[7];
        var d1Image0 = new Img[3];
        var d1Image1 = new Img[3];
        for (var j = 0; j < 7; j++)
        {
            var level = 6 - j;
            int w = history[level][0][0].Width, h = history[level][0][0].Height;
            g0Images[j] = [New(w, h), New(w, h), New(w, h)];
            g1Temp0[j] = Enumerable.Range(0, 2 * M).Select(_ => New(w, h)).ToArray();
            g1Image[j] = New(w, h, Format.R16G16B16A16_Float);
            if (j >= 4)
            {
                d1Image0[j - 4] = New(w, h, Format.R16G16B16A16_Float);
                d1Image1[j - 4] = New(w, h, Format.R16G16B16A16_Float);
            }
        }

        for (var i = 0; i < generated; i++)
        {
            var p = new OutputPass();
            var cb = outCb[i];
            for (var j = 0; j < 7; j++)
            {
                var level = 6 - j;
                var hist = history[level];
                var T = hist.Length;
                int w = hist[0][0].Width, h = hist[0][0].Height;
                int gx = Groups(w, 7, 3), gy = Groups(h, 7, 3);
                var scratch = a0Images[level]; // Alpha0's features of this level, free after the prepass (MAKO reuses them)

                var add = j == 0 ? black : g1Image[j - 1];
                p.Gamma0[j] = new Pass[T];
                for (var t = 0; t < T; t++)
                    p.Gamma0[j][t] = new Pass(cs[257], hist[(t + T - 1) % T].Concat(hist[t]).Append(add).ToArray(),
                        g0Images[j], [bnw, eab], cb, gx, gy);

                var beta = beta1Images[j == 0 ? 5 : 6 - j];
                p.Gamma1[j] =
                [
                    new Pass(cs[259], g0Images[j], g1Temp0[j], [bnb], null, gx, gy),
                    new Pass(cs[260], g1Temp0[j], scratch, [bnb], null, gx, gy),
                    new Pass(cs[261], scratch, g1Temp0[j], [bnb], null, gx, gy),
                    new Pass(cs[262], g1Temp0[j].Append(add).Append(beta).ToArray(), [g1Image[j]], [bnb, eab], cb, gx, gy),
                ];

                if (j < 4) continue;
                var k = j - 4;
                var dAdd0 = k == 0 ? black : d1Image0[k - 1];
                var dAdd2 = k == 0 ? black : d1Image1[k - 1];
                var prevGamma = g1Image[j - 1];

                // Delta0 writes into Gamma0's images and the first half of Gamma1's temporaries, as in MAKO.
                p.Delta0[k] = new Pass[T][];
                for (var t = 0; t < T; t++)
                {
                    var pair = hist[(t + T - 1) % T].Concat(hist[t]);
                    p.Delta0[k][t] =
                    [
                        new Pass(cs[257], pair.Append(dAdd0).ToArray(), g0Images[j], [bnw, eab], cb, gx, gy),
                        new Pass(cs[258], pair.Append(prevGamma).Append(dAdd0).ToArray(), g1Temp0[j].Take(M).ToArray(), [bnw, eab], cb, gx, gy),
                    ];
                }

                var source0 = g0Images[j];
                var source1 = g1Temp0[j].Take(M).ToArray();
                var temporary0 = scratch;
                // Quality: Gamma0's 3 images and one spare of Gamma1's; performance: Gamma0's first 2 (as in MAKO).
                var primarySpare = M == 2 ? g0Images[j].Concat(g1Temp0[j].Skip(M).Take(1)).ToArray() : g0Images[j].Take(2).ToArray();
                var second0 = temporary0.Take(M).ToArray();
                var second1 = primarySpare.Take(M).ToArray();
                p.Delta1[k] =
                [
                    new Pass(cs[263], source0, temporary0, [bnb], null, gx, gy),
                    new Pass(cs[264], temporary0, primarySpare, [bnb], null, gx, gy),
                    new Pass(cs[265], primarySpare, temporary0, [bnb], null, gx, gy),
                    new Pass(cs[266], temporary0.Append(dAdd0).Append(beta).ToArray(), [d1Image0[k]], [bnb, eab], cb, gx, gy),
                    new Pass(cs[271], source1, second0, [bnb], null, gx, gy),
                    new Pass(cs[272], second0, second1, [bnb], null, gx, gy),
                    new Pass(cs[273], second1, second0, [bnb], null, gx, gy),
                    new Pass(cs[274], second0.Append(dAdd2).ToArray(), [d1Image1[k]], [bnb, eab], cb, gx, gy),
                ];
            }

            // Generate: previous frame, newest frame, motion and occlusion of the finest level.
            for (var s = 0; s < 2; s++)
            {
                var newest = Sources[s];
                var previous = Sources[1 - s];
                p.Generate[s] = new Pass(cs[256], [previous, newest, g1Image[6], d1Image0[2], d1Image1[2]], [Outputs[i]],
                    [bnb, eab], cb, Groups(width, 15, 4), Groups(height, 15, 4));
            }
            _passes.Add(p);
        }
    }

    /// <summary>The slot the next captured frame must be copied into.</summary>
    public Img NextSource => Sources[_frame % 2];

    /// <summary>
    /// Runs the graph after the newest frame was copied into <see cref="NextSource"/>. Afterwards
    /// <see cref="Outputs"/> hold the frames between the previous and the newest one, in order.
    /// The first frame only builds the history (returns false): there is nothing to interpolate yet.
    /// </summary>
    public bool Process()
    {
        var f = _frame;
        foreach (var pass in _mipmaps[f % 2]) pass.Run(_c);
        for (var stage = 0; stage < 3; stage++)
            for (var k = 6; k >= 0; k--) _alpha0[k][stage].Run(_c);
        for (var k = 6; k >= 0; k--) _alpha1[k][f % _alpha1[k].Length].Run(_c);
        _beta0[f % 3].Run(_c);
        foreach (var pass in _beta1) pass.Run(_c);

        var ready = f > 0;
        if (ready)
            foreach (var p in _passes.Take(_count))
            {
                for (var j = 0; j < 7; j++)
                {
                    p.Gamma0[j][f % p.Gamma0[j].Length].Run(_c);
                    foreach (var pass in p.Gamma1[j]) pass.Run(_c);
                    if (j < 4) continue;
                    foreach (var pass in p.Delta0[j - 4][f % p.Delta0[j - 4].Length]) pass.Run(_c);
                    foreach (var pass in p.Delta1[j - 4]) pass.Run(_c);
                }
                p.Generate[f % 2].Run(_c);
            }
        _frame++;
        return ready;
    }

    private static LsfgConstants Constants(float timestamp, float flow) => new()
    {
        ResolutionInvScale = flow,
        Timestamp = timestamp,
        UiThreshold = 0.5f,
    };

    private static ID3D11Buffer ConstantBuffer(ID3D11Device d, LsfgConstants value)
    {
        var buffer = d.CreateBuffer(new BufferDescription(48, BindFlags.ConstantBuffer, ResourceUsage.Default));
        d.ImmediateContext.UpdateSubresource(value, buffer);
        return buffer;
    }

    private static ID3D11SamplerState Sampler(ID3D11Device d, TextureAddressMode mode, Color4 border) =>
        d.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = mode, AddressV = mode, AddressW = mode,
            ComparisonFunc = ComparisonFunction.Never,
            BorderColor = border,
            MinLOD = 0, MaxLOD = float.MaxValue,
            MaxAnisotropy = 1,
        });

    private T Own<T>(T item) where T : IDisposable { _owned.Add(item); return item; }

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
    }
}
