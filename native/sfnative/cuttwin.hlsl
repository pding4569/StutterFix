// 시험: 같은 장면을 잘라 그린 것(a)과 통째로 그린 것(b)을 픽셀마다 비교한다. o[3] 은 투명도를 뺀 색만, o[4..] 는 화면을 64x36 칸으로 나눈 자리별 수(색만)
Texture2D<float4> a : register(t0); Texture2D<float4> b : register(t1); RWStructuredBuffer<uint> o : register(u0);
cbuffer P : register(b0) { uint w, h, map, y; };
[numthreads(8, 8, 1)] void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= w || id.y >= h) return; float4 p = a.Load(int3(id.xy, 0)), q = b.Load(int3(id.xy, 0)); if (!any(asuint(p) != asuint(q))) return;
    float4 d = abs(p - q); InterlockedAdd(o[0], 1); InterlockedMax(o[1], (uint)(max(max(d.r, d.g), max(d.b, d.a)) * 255 + 0.5)); InterlockedMin(o[2], id.y << 16 | id.x);
    if (any(asuint(p.rgb) != asuint(q.rgb))) { InterlockedAdd(o[3], 1); if (map) InterlockedAdd(o[4 + id.y * 36 / h * 64 + id.x * 64 / w], 1); }
}
