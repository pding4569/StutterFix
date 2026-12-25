// CameraFilterPack_Blur_BlurHole 의 같은 결과를 두 단계로. 간격이 정수라 25자리가 모두 텍셀 한가운데이고 원본 그림이 8비트면, 합은 정수라서 세로 합(holepre) 다섯 개를 가로로 더해도 같다.
// 실수 계산 차례가 달라 아주 조금(3e-6 미만) 어긋날 수 있으므로, 그 안에서 8비트 값이 바뀌는 픽셀만 원본 식으로 다시 센다.
// 8비트로 줄이는 규칙(실측, tools/ropcheck): NVIDIA 는 4096단계로 버린 뒤 반올림(경계 255개 모두 일치), WARP 는 그대로 반올림. 둘 다 살핀다. 컴파일: ps_4_0, O3, 엄격한 계산
cbuffer Game : register(b0) { float4 c[6]; }
Texture2D src : register(t0); Texture2D<uint> col : register(t1); SamplerState smp : register(s0);
static const float K=asfloat(0x3e23d70bu);   // 0.4f*0.4f 를 float 로 반올림한 값
float4 main(float2 v:TEXCOORD0, float4 pos:SV_Position) : SV_Target
{
    const float2 uv=mad(v,c[5].xy,c[5].zw), d=-uv+c[3].xy; const float t=saturate((1/(c[2].w*0.15))*(sqrt(dot(d,d))+-c[2].z)), e=mad(t,-2,3), z=(1+-mad(-e,t*t,1))*c[3].z;
    const float3 o=src.SampleLevel(smp,uv,0).xyz;
    [branch] if(c[3].w==0 && abs(z)<1.0/640) return float4(o,1);
    uint3 q=0; bool gap=false; const int2 at=int2(uv*c[4].xy); const int w=(int)c[2].y, m=(int)c[4].x-1;
    [unroll] for(int k=-2;k<=2;k++) { const uint x=col.Load(int3(clamp(at.x+k*w,0,m),at.y,0)); if(x==0) gap=true; const uint p=x-1, h=p/1276; q+=uint3(p-h*1276,h%1276,h/1276); }
    const float3 n=(float3)q*(1.0/6375.0), b=mad(c[3].www,n-o,o), f=mad(z.xxx,n-b,b), lo=f-3e-6, hi=f+3e-6;
    [branch] if(gap || any(ceil(floor(lo*4096)*(255.0/4096)-0.5)!=ceil(floor(hi*4096)*(255.0/4096)-0.5)) || any(floor(lo*255+0.5)!=floor(hi*255+0.5)))
    {
        float3 sum=0; [unroll] for(int i=-2;i<=2;i++) [unroll] for(int j=-2;j<=2;j++) sum=mad(K.xxx,src.SampleLevel(smp,mad(uv,c[4].xy,float2((float)i*c[2].y,(float)j*c[2].y))/c[4].xy,0).xyz,sum);
        const float3 a=mad(c[3].www,mad(sum,0.25,-o),o); return float4(mad(z.xxx,mad(sum,0.25,-a),a),1);
    }
    return float4(f,1);
}
