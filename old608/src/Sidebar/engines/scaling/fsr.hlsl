// SPDX-License-Identifier: GPL-3.0-or-later
// Sidebar: AMD FidelityFX Super Resolution 1 (MIT, see third_party/LICENSE-FidelityFX-FSR.txt), 32-bit path.
// Compiled twice by the build: -D SIDEBAR_EASU (upscale) and -D SIDEBAR_RCAS (sharpen).
cbuffer Fsr : register(b0)
{
    float4 Size;   // source width, height, output width, height
    float4 Params; // x: RCAS sharpness in stops (0 = most)
};
#define A_GPU 1
#define A_HLSL 1
SamplerState samLinearClamp : register(s1);
#include "third_party/ffx_a.h"
Texture2D InputTexture : register(t0);
RWTexture2D<float4> OutputTexture : register(u0);
#if SIDEBAR_EASU
#define FSR_EASU_F 1
AF4 FsrEasuRF(AF2 p) { return InputTexture.GatherRed(samLinearClamp, p, int2(0, 0)); }
AF4 FsrEasuGF(AF2 p) { return InputTexture.GatherGreen(samLinearClamp, p, int2(0, 0)); }
AF4 FsrEasuBF(AF2 p) { return InputTexture.GatherBlue(samLinearClamp, p, int2(0, 0)); }
#endif
#if SIDEBAR_RCAS
#define FSR_RCAS_F 1
AF4 FsrRcasLoadF(ASU2 p) { return InputTexture.Load(int3(ASU2(p), 0)); }
void FsrRcasInputF(inout AF1 r, inout AF1 g, inout AF1 b) {}
#endif
#include "third_party/ffx_fsr1.h"

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= (uint)Size.z || id.y >= (uint)Size.w) return;
    AF3 c;
#if SIDEBAR_EASU
    AU4 c0, c1, c2, c3;
    FsrEasuCon(c0, c1, c2, c3, Size.x, Size.y, Size.x, Size.y, Size.z, Size.w);
    FsrEasuF(c, id.xy, c0, c1, c2, c3);
#else
    AU4 con;
    FsrRcasCon(con, Params.x);
    FsrRcasF(c.r, c.g, c.b, id.xy, con);
#endif
    OutputTexture[id.xy] = float4(c, 1);
}
