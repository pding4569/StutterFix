// cutmany.hlsl 과 같고, 혼합 모드 장식(SpritesDefault/Grab)이 저장한 화면을 읽을 자리(TEXCOORD1)까지 그대로 넘긴다
struct V { float4 p : SV_POSITION; float4 c : COLOR0; float2 t : TEXCOORD0; float4 g : TEXCOORD1; };
struct O { float4 p : SV_POSITION; float4 c : COLOR0; float2 t : TEXCOORD0; float4 g : TEXCOORD1; uint n : SV_ViewportArrayIndex; };
[instance(16)] [maxvertexcount(3)] void main(triangle V i[3], uint n : SV_GSInstanceID, inout TriangleStream<O> s)
{
    [unroll] for (int k = 0; k < 3; k++) { O o; o.p = i[k].p; o.c = i[k].c; o.t = i[k].t; o.g = i[k].g; o.n = n; s.Append(o); }
}
