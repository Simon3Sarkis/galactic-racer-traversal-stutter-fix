// Glidepath's in-game overlay (overlay.cpp): coloured quads and text from a
// one-channel font atlas. Compiled by build.bat with fxc into dist\overlay_*.h.

cbuffer Screen : register(b0)
{
    float2 inv;      // 2 / width, 2 / height of the back buffer
    float  bright;   // 1 for SDR; more for scRGB (FP16) back buffers, where 1.0 is only 80 nits
    float  pad;
};

struct VI { float2 p : POSITION; float2 t : TEXCOORD; float4 c : COLOR; };
struct VO { float4 p : SV_Position; float2 t : TEXCOORD; float4 c : COLOR; };

VO VS(VI i)
{
    VO o;
    o.p = float4(i.p.x * inv.x - 1.0, 1.0 - i.p.y * inv.y, 0.0, 1.0);
    o.t = i.t;
    o.c = i.c;
    return o;
}

Texture2D    Atlas : register(t0);
SamplerState Lin   : register(s0);

float4 PS(VO i) : SV_Target
{
    return float4(i.c.rgb * bright, i.c.a * Atlas.Sample(Lin, i.t).r);
}
