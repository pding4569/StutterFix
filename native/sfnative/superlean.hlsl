// CameraFilterPack_AAA_SuperComputer 의 같은 계산, 적은 일. 원본은 픽셀마다 격자 칸 45개의 난수(sin/cos 90번)를 다시 구하지만
// 난수는 정수 칸 번호와 시간만으로 정해지고 한 화면에서 쓰는 칸은 610개뿐이다. 그 표를 프레임마다 한 번 GPU 로 만들고(Table) 픽셀에서는 읽기만 한다(Main).
// 또 가운데 타원 안은 효과의 몫이 정확히 0 이라 원본 픽셀이 그대로 나온다: 그 자리는 계산하지 않는다.
// 컴파일: ps_4_0/cs_5_0, O3, 엄격한 계산(/Gis). 원본의 mad 자리까지 같게 둔다. 바이트는 tools/supercheck 가 만들고 원본과 견준다
// 식과 차례는 원본 기계어와 같게 둔다(반올림까지 같아야 한다).
cbuffer Game : register(b0) { float4 c[10]; }
#define NA 21
#define NB 13
#define TABLE (NA*NA+NB*NB)
float2 Hash(float2 cell) { float a=dot(cell,float2(591.320007,154.076996))+c[2].x, b=dot(cell,float2(391.320007,49.077000))+c[2].x; return float2(frac(sin(a)),frac(cos(b))); }
#ifdef TABLE_CS
RWBuffer<float2> table : register(u0);
[numthreads(64,1,1)] void main(uint i:SV_DispatchThreadID)
{
    if(i>=TABLE) return; float2 cell; const uint k=i-NA*NA;
    if(i<NA*NA) cell=float2((float)(int(i%NA)-5),(float)(int(i/NA)-5)); else cell=float2((float)(int(k%NB)-6),(float)(int(k/NB)-6))+floor(c[2].x+50);
    table[i]=Hash(cell);
}
#else
Texture2D src : register(t0); SamplerState smp : register(s0);
#if KIND==2
// 비교 시험용: 표 없이 그 자리에서 난수를 구한다
#elif KIND==0
Buffer<float2> table : register(t1);
#define AT(i) table[i]
#else
cbuffer T : register(b1) { float4 table[TABLE]; }
#define AT(i) table[i].xy
#endif
#if KIND==2
#define PICK Hash(whole+float2(i,j))
#else
#define PICK AT(at+j*width+i)
#endif
// 가장 가까운 두 점까지의 거리(체비쇼프). x 가 가장 가까움
float2 Near(int at,int width,float2 f,float2 whole)
{
    float2 d=8;
    [unroll] for(int j=-1;j<=1;j++) [unroll] for(int i=-1;i<=1;i++)
    {
        float2 o=float2(i,j)-f, g=mad(PICK,c[4].z,o); const float m=max(abs(g.y),abs(g.x));
        d.y=min(d.y,max(d.x,m)); d.x=min(d.x,m);
    }
    return d;
}
float2 Smooth(float2 x,float2 top) { return mad(-mad(x,-2,3),x*x,top); }
float4 main(float2 v:TEXCOORD0) : SV_Target
{
    const float2 uv=mad(v,c[9].xy,c[9].zw); const float4 s=src.Sample(smp,uv); const float2 p=uv-0.5, q=p+p;
    const float2 e=mad(-p,2,c[6].yz); float m=sqrt(dot(e,e))-c[6].w; m=saturate((1/(c[7].x*0.15))*m);
#if CUT
    // 가운데: 원본도 (s-y)+y 라 원본 픽셀이 나온다. 더한 빛이 20*25.4 아래면 그 반올림 오차(5e-5)는 8비트 한 칸의 1/40 이라 바이트가 같다
    [branch] if(m<=0 && c[4].x*max(abs(c[5].x),max(abs(c[5].y),abs(c[5].z)))<20 && c[4].x>=0) return float4(s.xyz,1);
#endif
    const float2 fl=c[2].xx*float2(1.3,3048.656006); const float k=floor(fl.x), n0=frac(sin(k)*43758.546875), n1=frac(sin(k+1)*43758.546875);
    const float flick=mad(mad(frac(fl.y),n1-n0,n0),0.8,0.4);
    // 원본은 0.6 에 0.7 을 실행 중에 곱한다. 컴파일러가 미리 곱하면 마지막 자리가 달라져(0.42 != 0.6f*0.7f) 비트로 적는다
    static const float amps[3]={asfloat(0x3f19999a),asfloat(0x3ed70a3e),asfloat(0x3e96872b)}, scales[3]={1,3,9};
    float sum=0; const int baseB=(int)floor(c[2].x+50);
    [unroll] for(int i=0;i<3;i++)
    {
        const float amp=amps[i]; const float2 u=q*scales[i], whole=floor(mad(q,scales[i],5)); const int2 cell=(int2)whole; const float2 d=Near((cell.y+5)*NA+cell.x+5,NA,frac(u),whole); const float edge=mad(-d.x,c[4].y,d.y);
        if(i>0)
        {
            const float2 w=mad(u,0.5,c[2].xx), wholeB=floor(w+50); const int2 cw=(int2)wholeB-baseB; const float2 d2=Near(NA*NA+(cw.y+6)*NB+cw.x+6,NB,frac(w),wholeB); const float z=mad(-d2.x,c[4].y,d2.y);
            const float2 ab=Smooth(float2(saturate(edge*10),saturate(z*12.5)),float2(1,1.5)); float b=ab.y*ab.x; b*=b; sum=mad(amp,b,sum);
        }
        float x=mad(Smooth(saturate(edge*asfloat(0x40555555)).xx,1).x,5.5,0.1); const float fx=floor(x); const float3 h=frac(float3(x*2345.120117,sin(fx+1)*43758.546875,sin(fx)*43758.546875)); x=mad(h.x,h.y-h.z,h.z);
        sum = i>0 ? mad(amp,x,sum) : mad(amp*x,flick,sum);
    }
    float g=exp2(sqrt(dot(q,q))*asfloat(0xbf5d9914)); g=exp2(log2(sum*g*1.2)*2.5)*c[4].x;
    m=Smooth(m.xx,1).x; const float3 y=mad(g,c[5].xyz,s.xyz), r=mad(m,s.xyz-y,y); return float4(mad(1-c[6].x,s.xyz-r,r),1);
}
#endif
