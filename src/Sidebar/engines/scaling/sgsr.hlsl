// SPDX-License-Identifier: GPL-3.0-or-later
// Sidebar: Snapdragon Game Super Resolution 1 (BSD-3-Clause, see third_party/LICENSE-snapdragon-gsr.txt) as a pixel shader.
cbuffer Blit : register(b0)
{
    float4 Src;   // source width, height, 1/width, 1/height
    float4 Dst;
};
SamplerState samLinearClamp : register(s1);
Texture2D<half4> InputTexture : register(t0);
#define SGSR_MOBILE
#define SGSR_H 1
half4 SGSRRH(float2 p) { return InputTexture.GatherRed(samLinearClamp, p); }
half4 SGSRGH(float2 p) { return InputTexture.GatherGreen(samLinearClamp, p); }
half4 SGSRBH(float2 p) { return InputTexture.GatherBlue(samLinearClamp, p); }
half4 SGSRAH(float2 p) { return InputTexture.GatherAlpha(samLinearClamp, p); }
half4 SGSRRGBH(float2 p) { return InputTexture.SampleLevel(samLinearClamp, p, 0); }
half4 SGSRH(float2 p, uint channel)
{
    if (channel == 0) return SGSRRH(p);
    if (channel == 1) return SGSRGH(p);
    if (channel == 2) return SGSRBH(p);
    return SGSRAH(p);
}
#include "third_party/sgsr1_mobile.h"
struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
float4 ps_sgsr(V i) : SV_Target
{
    half4 c = half4(0, 0, 0, 1);
    SgsrYuvH(c, i.uv, float4(Src.zw, Src.xy));
    return float4(saturate(c.rgb), 1);
}
