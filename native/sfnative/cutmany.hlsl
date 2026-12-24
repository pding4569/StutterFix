// 필요한 칸만 그리기: 삼각형 하나를 가위 열여섯 개로 한 번에 자른다. 정점 값은 그대로 넘기므로 남는 픽셀은 원래와 같다.
// 뷰포트 열여섯 개는 모두 같은 값이고, 번호는 가위 사각형을 고르는 데만 쓴다. 남는 자리의 가위는 빈 사각형이다.
// 입출력 모양은 게임의 Sprites/Default, Sprites/Tile, Legacy Particles/Additive 정점 셰이더와 같다
struct V { float4 p : SV_POSITION; float4 c : COLOR0; float2 t : TEXCOORD0; };
struct O { float4 p : SV_POSITION; float4 c : COLOR0; float2 t : TEXCOORD0; uint n : SV_ViewportArrayIndex; };
[instance(16)] [maxvertexcount(3)] void main(triangle V i[3], uint n : SV_GSInstanceID, inout TriangleStream<O> s)
{
    [unroll] for (int k = 0; k < 3; k++) { O o; o.p = i[k].p; o.c = i[k].c; o.t = i[k].t; o.n = n; s.Append(o); }
}
