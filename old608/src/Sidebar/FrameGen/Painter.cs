// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace Sidebar.FrameGen;

/// <summary>
/// Small things drawn over a picture: the mouse pointer into a DXGI-captured frame ("Scale cursor") and the
/// "Draw FPS" counter at the top left of the output, both with transparency.
/// </summary>
internal sealed class Painter : IDisposable
{
    private readonly ID3D11DeviceContext _c;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _alpha, _text;
    private readonly ID3D11BlendState _blend;
    private readonly ID3D11SamplerState _point;
    private readonly ID3D11Buffer _cb;

    public Painter(ID3D11Device d)
    {
        _c = d.ImmediateContext;
        _vs = d.CreateVertexShader(Cso("blit_vs"));
        _alpha = d.CreatePixelShader(Cso("blit_alpha"));
        _text = d.CreatePixelShader(Cso("text"));
        var blend = new BlendDescription();
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.SourceAlpha, DestinationBlend = Blend.InverseSourceAlpha, BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One, DestinationBlendAlpha = Blend.InverseSourceAlpha, BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blend = d.CreateBlendState(blend);
        _point = d.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipPoint,
            AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp, AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never, MaxAnisotropy = 1, MaxLOD = float.MaxValue,
        });
        _cb = d.CreateBuffer(new BufferDescription(80, BindFlags.ConstantBuffer, ResourceUsage.Default));
    }

    /// <summary>Draws the pointer into a frame (before frame generation and scaling, as part of the picture).</summary>
    public void Pointer(ID3D11RenderTargetView target, PointerImage p)
    {
        Draw(target, _alpha, p.Srv, p.X, p.Y, p.Width, p.Height);
    }

    /// <summary>"Draw FPS": real and shown frame rate at the top left, e.g. "60/120 FPS".</summary>
    /// <summary>
    /// Draw FPS: top right (top left is where overlays sit), a little below the edge, small: white on a darkened,
    /// see-through background with a character of room on both sides.
    /// </summary>
    public void Fps(ID3D11RenderTargetView target, int outputWidth, int outputHeight, double real, double shown)
    {
        const string glyphs = "0123456789 /.FPS";
        var text = shown > real + 0.5 ? $" {Math.Round(real)}/{Math.Round(shown)} FPS " : $" {Math.Round(real)} FPS ";
        text = text.Length > 16 ? text[..16] : text;
        var data = new uint[20];
        for (var i = 0; i < text.Length; i++) data[i] = (uint)Math.Max(0, glyphs.IndexOf(text[i]));
        var box = MemoryMarshal.Cast<uint, float>(data.AsSpan(16, 4));
        box[0] = text.Length;
        var scale = Math.Max(1, (int)Math.Round(outputHeight / 720.0)); // 2 on 1440p / 1600p screens, 3 on 4K
        _c.UpdateSubresource(data, _cb);
        var w = text.Length * 7 * scale;
        var h = 9 * scale;
        var margin = Math.Max(8, outputHeight / 50);
        Draw(target, _text, null, outputWidth - w - margin, outputHeight / 18, w, h);
    }

    private void Draw(ID3D11RenderTargetView target, ID3D11PixelShader ps, ID3D11ShaderResourceView? srv, int x, int y, int w, int h)
    {
        _c.OMSetRenderTargets(target);
        _c.OMSetBlendState(_blend);
        _c.RSSetViewport(new Viewport(x, y, w, h));
        _c.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _c.VSSetShader(_vs);
        _c.PSSetShader(ps);
        _c.PSSetConstantBuffer(0, _cb);
        if (srv is not null) _c.PSSetShaderResource(0, srv);
        _c.PSSetSampler(0, _point);
        _c.Draw(3, 0);
        _c.PSSetShaderResource(0, null!);
        _c.OMSetBlendState(null);
    }

    private static byte[] Cso(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "engines", "scaling", name + ".cso"));

    public void Dispose()
    {
        _cb.Dispose();
        _point.Dispose();
        _blend.Dispose();
        _text.Dispose();
        _alpha.Dispose();
        _vs.Dispose();
    }
}
