// GPU 가 실수를 8비트 색으로 줄이는 규칙 확인용(255x4). 0·1줄: 4096단계 버림 규칙의 경계와 바로 아래, 2·3줄: 정확한 .5 의 바로 위와 아래
float4 main(float4 p:SV_Position) : SV_Target
{
    const uint k=(uint)p.x, r=(uint)p.y; const float b=(float)((2*k+1)*2048/255+1)*(1.0/4096), h=((float)k+0.5)/255;
    return (r==0?b:r==1?asfloat(asuint(b)-1):r==2?h+1.5e-6:h-1.5e-6).xxxx;
}
