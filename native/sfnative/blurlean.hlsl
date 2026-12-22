// 움직임 흐림의 마지막 단계(재구성)를 같은 식으로 다시 쓴 것. 깊이 그림이 한 값일 때만 쓴다: 그때 앞뒤 가림 항은 정확히 1 이라 깊이를 읽을 필요가 없다.
// 자리(레지스터)는 게임이 묶어 둔 그대로다. 곱하고 더하기를 한 번에 하는 곳(mad)까지 원본과 같게 두어 8비트 결과가 같다(tools/blurcheck, 게임 안 쌍둥이 검사).
// fxc /T ps_4_0 /O3 /Gis /E main /Vn blur_lean /Fh blurlean_shader_bytes.h blurlean.hlsl
// 시험용 변형: DEPTH=1 깊이를 읽는 원본 식, SPEED=0 속도를 첫 자리 값으로 봄, LOOP 반복 방식(풀어 쓴 것이 더 빠르다)
#ifndef DEPTH
#define DEPTH 0
#endif
#ifndef SPEED
#define SPEED 1
#endif
#ifndef LOOP
#define LOOP unroll
#endif
cbuffer A:register(b0){float4 a[22];}
Texture2D nearMax:register(t0);Texture2D scene:register(t1);Texture2D speed:register(t2);Texture2D noise:register(t4);
SamplerState sScene:register(s0);SamplerState sSpeed:register(s2);SamplerState sNear:register(s3);SamplerState sNoise:register(s4);
#if DEPTH
cbuffer B:register(b1){float4 b[8];}
Texture2D depth:register(t3);SamplerState sDepth:register(s1);
float Eye(float2 uv) { return 1/mad(b[7].x,depth.SampleLevel(sDepth,uv,0).x,b[7].y); }
#endif
static const float K=0.0999999642;   // 비트 3dccccc8. 원본의 smoothstep(0.95v, 1.05v) 가 실수로 뺀 값이라 0.1 로 쓰면 8비트 결과가 수십 픽셀에서 1 다르다
float4 main(float4 where:SV_POSITION,float2 uv:TEXCOORD0):SV_Target
{
    const bool flip=a[3].y<0; const float2 uvv=float2(uv.x,flip?1-uv.y:uv.y);
    const float2 vn=nearMax.SampleLevel(sNear,uvv,0).xy; const float4 c=scene.SampleLevel(sScene,uv,0)*0.75; const float2 vx=speed.SampleLevel(sSpeed,uvv,0).xy;
    const float j=mad(noise.SampleLevel(sNoise,uv*11,0).x,2,-1), den=a[18].x+10, lvx=sqrt(dot(vx,vx)), ilvx=1/(lvx*K); float4 sum=c; float w=0.75;
#if DEPTH
    const float zd=Eye(uv);
#endif
    [LOOP] for(int l=0;l<11;l++)
    {
        if(l==5) continue;
        const float t=mad(mad(j,a[18].x,(float)l)/den,2,-1); const float2 d=vn*t, y=mad(vn,t.xx,uv), e=uv-y;
#if SPEED
        const float2 vy=speed.SampleLevel(sSpeed,float2(y.x,flip?1-y.y:y.y),0).xy;
#else
        const float2 vy=vx;
#endif
        const float le=sqrt(dot(e,e)), ld=sqrt(dot(d,d)), lvy=sqrt(dot(vy,vy));
#if DEPTH
        const float zy=Eye(y), g=saturate(1-(zy-zd)/a[21].x), f=saturate(1-(zd-zy)/a[21].x); float k=mad(f,max(1-le/lvx,0),g*max(1-ld/lvy,0));
#else
        float k=max(1-le/lvx,0)+max(1-ld/lvy,0);
#endif
        float p=saturate(1/(lvy*K)*mad(-lvy,0.95,ld)), q=saturate(ilvx*mad(-lvx,0.95,le)); p=mad(-mad(p,-2,3),p*p,1); q=mad(-mad(q,-2,3),q*q,1); k+=dot(p.xx,q.xx);
        sum=mad(scene.SampleLevel(sScene,y,0),k.xxxx,sum); w+=k;
    }
    return sum/w;
}
