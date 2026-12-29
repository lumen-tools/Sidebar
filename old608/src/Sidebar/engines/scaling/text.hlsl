// SPDX-License-Identifier: GPL-3.0-or-later
// Sidebar: "Draw FPS" as in Lossless Scaling, a small, quiet counter at the top right of the output (5x7 pixel font):
// white on a darkened, see-through background.
cbuffer Text : register(b0)
{
    uint4 Chars[4];   // up to 16 characters, one per uint: index into the font
    float4 Box;       // characters, pixel scale, 0, 0
};
static const uint Font[112] = { 14, 17, 25, 21, 19, 17, 14, 4, 6, 4, 4, 4, 4, 14, 14, 17, 16, 8, 4, 2, 31, 15, 16, 16, 14, 16, 16, 15, 8, 12, 10, 9, 31, 8, 8, 31, 1, 15, 16, 16, 17, 14, 12, 2, 1, 15, 17, 17, 14, 31, 16, 8, 4, 2, 2, 2, 14, 17, 17, 14, 17, 17, 14, 14, 17, 17, 30, 16, 8, 6, 0, 0, 0, 0, 0, 0, 0, 16, 8, 8, 4, 2, 2, 1, 0, 0, 0, 0, 0, 6, 6, 31, 1, 1, 15, 1, 1, 1, 15, 17, 17, 15, 1, 1, 1, 30, 1, 1, 14, 16, 16, 15 }; // "0123456789 /.FPS", 7 rows of 5 bits per character
struct V { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
float4 ps_text(V i) : SV_Target
{
    uint count = (uint)Box.x;
    float2 cell = float2(i.uv.x * count, i.uv.y);
    uint index = min((uint)cell.x, 15u);
    uint ch = Chars[index / 4][index % 4];
    // Glyph area: 5x7 in a 7x9 cell (one pixel of margin on each side).
    int gx = (int)floor(frac(cell.x) * 7.0) - 1;
    int gy = (int)floor(cell.y * 9.0) - 1;
    bool on = gx >= 0 && gx < 5 && gy >= 0 && gy < 7 && ((Font[min(ch, 15u) * 7 + gy] >> gx) & 1u) != 0;
    return on ? float4(1.0, 1.0, 1.0, 0.95) : float4(0.0, 0.0, 0.0, 0.4);
}
