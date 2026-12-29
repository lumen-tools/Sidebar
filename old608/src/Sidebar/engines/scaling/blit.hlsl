// SPDX-License-Identifier: GPL-3.0-or-later
// Sidebar: draws a frame into the output window, with the simple scaling methods.
// Compiled by the build (fxc): vs_main (vs_5_0) and one pixel shader per method (ps_5_0).

cbuffer Blit : register(b0)
{
    float4 Src;   // source width, height, 1/width, 1/height
    float4 Dst;   // output width, height, sharpness 0..1, integer prescale
};

Texture2D<float4> Tex : register(t0);
SamplerState PointClamp : register(s0);
SamplerState LinearClamp : register(s1);

struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

V vs_main(uint id : SV_VertexID)
{
    V o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float4 ps_point(V i) : SV_Target { return float4(Tex.SampleLevel(PointClamp, i.uv, 0).rgb, 1); }

float4 ps_linear(V i) : SV_Target { return float4(Tex.SampleLevel(LinearClamp, i.uv, 0).rgb, 1); }

// Catmull-Rom bicubic from 9 bilinear taps.
float4 ps_bicubic(V i) : SV_Target
{
    float2 pos = i.uv * Src.xy;
    float2 center = floor(pos - 0.5) + 0.5;
    float2 f = pos - center;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 off12 = w2 / w12;
    float2 t0 = (center - 1.0) * Src.zw;
    float2 t3 = (center + 2.0) * Src.zw;
    float2 t12 = (center + off12) * Src.zw;
    float3 c = 0;
    c += Tex.SampleLevel(LinearClamp, float2(t0.x, t0.y), 0).rgb * w0.x * w0.y;
    c += Tex.SampleLevel(LinearClamp, float2(t12.x, t0.y), 0).rgb * w12.x * w0.y;
    c += Tex.SampleLevel(LinearClamp, float2(t3.x, t0.y), 0).rgb * w3.x * w0.y;
    c += Tex.SampleLevel(LinearClamp, float2(t0.x, t12.y), 0).rgb * w0.x * w12.y;
    c += Tex.SampleLevel(LinearClamp, float2(t12.x, t12.y), 0).rgb * w12.x * w12.y;
    c += Tex.SampleLevel(LinearClamp, float2(t3.x, t12.y), 0).rgb * w3.x * w12.y;
    c += Tex.SampleLevel(LinearClamp, float2(t0.x, t3.y), 0).rgb * w0.x * w3.y;
    c += Tex.SampleLevel(LinearClamp, float2(t12.x, t3.y), 0).rgb * w12.x * w3.y;
    c += Tex.SampleLevel(LinearClamp, float2(t3.x, t3.y), 0).rgb * w3.x * w3.y;
    return float4(saturate(c), 1);
}

// Sharp bilinear: nearest neighbour to the largest whole factor, then bilinear for the rest.
// Only the seams between source pixels are blended, so pixel art stays sharp at any size.
float4 ps_sharp_bilinear(V i) : SV_Target
{
    float prescale = max(1.0, Dst.w);
    float2 texel = i.uv * Src.xy;
    float2 base = floor(texel);
    float2 frac_ = texel - base;
    float edge = 0.5 - 0.5 / prescale;
    float2 fromCenter = frac_ - 0.5;
    float2 blend = (fromCenter - clamp(fromCenter, -edge, edge)) * prescale + 0.5;
    return float4(Tex.SampleLevel(LinearClamp, (base + blend) * Src.zw, 0).rgb, 1);
}

// The mouse pointer drawn into a captured picture (DXGI capture with "Scale cursor"), with its own transparency.
float4 ps_alpha(V i) : SV_Target { return Tex.SampleLevel(PointClamp, i.uv, 0); }
