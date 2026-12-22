// 그림을 (1 << s) 텍셀 칸으로 나눠 칸마다 알파가 0 이 아닌 텍셀이 있는지 비트 하나로 적는다 (GPU 가 실제로 읽는 값 그대로, 압축 그림 포함)
// 스레드 하나가 32비트 한 개(가로 32칸)를 맡아 원자 연산 없이 쓴다
Texture2D<float4> t : register(t0); RWStructuredBuffer<uint> o : register(u0);
cbuffer P : register(b0) { uint w, h, s, words, rows, a, b, c; };
[numthreads(2, 32, 1)] void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= words || id.y >= rows) return;
    uint bits = 0, y0 = id.y << s, y1 = min(y0 + (1u << s), h);
    [loop] for (uint k = 0; k < 32; k++)
    {
        uint x0 = (id.x * 32 + k) << s, x1 = min(x0 + (1u << s), w); if (x0 >= w) break; bool any = false;
        [loop] for (uint y = y0; y < y1 && !any; y++) [loop] for (uint x = x0; x < x1; x++) if (t.Load(int3(x, y, 0)).a != 0) { any = true; break; }
        if (any) bits |= 1u << k;
    }
    o[id.y * words + id.x] = bits;
}
