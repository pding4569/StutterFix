// CameraFilterPack_Blur_BlurHole 의 같은 계산, 적은 일. 원본은 화면 모든 픽셀에서 25자리를 읽지만
// 가운데 구멍 안은 흐림의 몫(z)이 0 이거나 8비트 한 칸의 절반에 못 미쳐 원본 픽셀이 그대로 나온다: 몫을 먼저 구해 그 자리는 한 번만 읽는다.
// 증명: 결과 = 원본 + z*(흐림-원본), |흐림-원본| <= 1 이라 z < 1/640 이면 바뀌는 양이 255/640 = 0.398칸 < 0.5칸. 안쪽 흐림(c[3].w)이 0 일 때만.
// 나머지 자리는 식과 차례(mad 자리까지)가 원본 기계어와 같다. 컴파일: ps_4_0, O3, 엄격한 계산(/Gis)
cbuffer Game : register(b0) { float4 c[6]; }
Texture2D src : register(t0); SamplerState smp : register(s0);
static const float K=asfloat(0x3e23d70bu);   // 0.4f*0.4f 를 float 로 반올림한 값
float4 main(float2 v:TEXCOORD0) : SV_Target
{
    const float2 uv=mad(v,c[5].xy,c[5].zw), d=-uv+c[3].xy; const float t=saturate((1/(c[2].w*0.15))*(sqrt(dot(d,d))+-c[2].z)), e=mad(t,-2,3), z=(1+-mad(-e,t*t,1))*c[3].z;
    const float3 o=src.SampleLevel(smp,uv,0).xyz;
    [branch] if(c[3].w==0 && abs(z)<1.0/640) return float4(o,1);
    float3 sum=0;
    [unroll] for(int i=-2;i<=2;i++) [unroll] for(int j=-2;j<=2;j++) sum=mad(K.xxx,src.SampleLevel(smp,mad(uv,c[4].xy,float2((float)i*c[2].y,(float)j*c[2].y))/c[4].xy,0).xyz,sum);
    const float3 a=mad(c[3].www,mad(sum,0.25,-o),o);
    return float4(mad(z.xxx,mad(sum,0.25,-a),a),1);
}
