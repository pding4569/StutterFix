// CameraFilterPack_Blur_BlurHole 두 단계 가운데 앞 단계: 세로 다섯 자리의 합(색마다 0~1275)을 32비트 정수 하나에 담는다(1276^3 < 2^32).
// 0 은 "안 그린 자리"다(검은 띠 가위 밖). 뒤 단계는 0 을 읽으면 원본 식으로 센다. 컴파일: ps_4_0, O3, 엄격한 계산
cbuffer Game : register(b0) { float4 c[6]; }
Texture2D src : register(t0);
uint main(float2 v:TEXCOORD0, float4 pos:SV_Position) : SV_Target
{
    const int2 at=int2(pos.xy); const int w=(int)c[2].y, m=(int)c[4].y-1; float3 n=0;
    [unroll] for(int j=-2;j<=2;j++) n+=src.Load(int3(at.x,clamp(at.y+j*w,0,m),0)).xyz;
    const uint3 q=(uint3)(n*255+0.5); return 1+q.x+1276*(q.y+1276*q.z);
}
