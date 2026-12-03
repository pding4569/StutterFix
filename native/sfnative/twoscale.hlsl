
cbuffer P : register(b0) { uint W; uint H; uint Y0; uint S; float tErr; float tUp; float tTime; uint mode; uint frame; uint probe; uint dilate; uint AH; };
Texture2D<float4> atlas : register(t0);
Texture2D<uint> cls : register(t1);
Texture2D<float4> prevLow : register(t2);
Texture2D<uint> rawIn : register(t3);
SamplerState lin : register(s0);
static const float2 LS = ceil(float2(W, H) / S);
uint2 Tiles() { return uint2((W+7)/8, (H+7)/8); }
float4 Low(float2 px) { return atlas.SampleLevel(lin, (clamp(px / S, 0.5, LS - 0.5) + float2(0, Y0)) / float2(W, AH), 0); }
float4 LowPx(int2 l) { return atlas.Load(int3(clamp(l, 0, int2(LS) - 1) + int2(0, Y0), 0)); }
float M(float3 v) { v = abs(v); return max(v.r, max(v.g, v.b)); }

float4 vs(uint id : SV_VertexID) : SV_Position { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 1, 1); }
void mask(float4 p : SV_Position) { if (cls.Load(int3(int2(p.xy) >> 3, 0)) != 0) discard; }
// 앞 카메라까지의 그림을 축소본 자리에 (src = 원래 camRT, S x S 상자 평균)
float4 shrink(float4 p : SV_Position) : SV_Target {
  float2 o = (p.xy - float2(0, Y0)) * S; float4 s = 0; float d = S * 0.25;
  s += atlas.SampleLevel(lin, (o + float2(-d,-d)) / float2(W,H), 0); s += atlas.SampleLevel(lin, (o + float2(d,-d)) / float2(W,H), 0);
  s += atlas.SampleLevel(lin, (o + float2(-d,d)) / float2(W,H), 0); s += atlas.SampleLevel(lin, (o + float2(d,d)) / float2(W,H), 0); return s * 0.25; }
float4 compose(float4 p : SV_Position) : SV_Target {
  uint c = cls.Load(int3(int2(p.xy) >> 3, 0));
  float4 v = c != 0 ? atlas.Load(int3(p.xy, 0)) : Low(p.xy);
  if (mode == 1 && c != 0) v.rgb = lerp(v.rgb, float3(1,0,0), 0.4);
  return v; }

RWTexture2D<uint> outC : register(u0);
Texture2D<uint> history : register(t5);
// 한 스레드가 한 칸을 판정한다. 원래 칸만 해시로 네 프레임에 나눈다.
[numthreads(8,8,1)] void pick(uint3 id : SV_DispatchThreadID) {
  uint2 tile = id.xy; if (any(tile >= Tiles())) return;
  uint c = cls.Load(int3(tile, 0));
  uint hash = tile.x * 7 + tile.y * 13;
  uint old = history.Load(int3(tile,0));
  uint r = old & 5;   // 1 = 원래 해상도, 4 = 이웃까지 넓힐 만큼 큰 오차
  if (c != 0 && (((hash + frame) & 3) == 0 || (old & 2) != 0)) {
    float err = 0;
    [loop] for (uint y=0;y<8;y++) [loop] for (uint x=0;x<8;x++) {
      uint2 p = tile*8+uint2(x,y);
      if (all(p < uint2(W,H))) err=max(err,M(atlas.Load(int3(p,0)).rgb-Low(p+0.5).rgb));
    }
    err = floor(saturate(err)*65535) / 65535.0; r = err > tErr ? (err > tErr * 3 ? 5 : 1) : 0;
  } else if (c == 0) {
    int n=8/S; float e=0, tm=0; int2 l0=tile*n;
    [loop] for(int y=0;y<n;y++) [loop] for(int x=0;x<n;x++) {
      int2 l=l0+int2(x,y); float3 v=LowPx(l).rgb;
      e=max(e,M(v*2-LowPx(l-int2(1,0)).rgb-LowPx(l+int2(1,0)).rgb));
      e=max(e,M(v*2-LowPx(l-int2(0,1)).rgb-LowPx(l+int2(0,1)).rgb));
      tm=max(tm,M(v-prevLow.Load(int3(clamp(l,0,int2(LS)-1),0)).rgb));
    }
    r=(e>tUp || tm>tTime)?5:0;
  }
  if(probe!=0 && (hash+frame)%probe==0) r|=2;
  outC[tile]=r;
}
[numthreads(8,8,1)] void spread(uint3 id : SV_DispatchThreadID) {
  if (any(id.xy >= Tiles())) return; int d = dilate; int2 mx = int2(Tiles()) - 1; uint r = rawIn.Load(int3(id.xy,0)) != 0 ? 1 : 0;
  [loop] for (int y = -d; y <= d; y++) [loop] for (int x = -d; x <= d; x++) r |= rawIn.Load(int3(clamp(int2(id.xy) + int2(x,y), 0, mx), 0)) & 4;
  r = r != 0 ? 1 : 0;
  outC[id.xy] = mode == 2 ? 1 : (mode == 3 ? 0 : r); }

// 쉼 상태에서 camRT만 읽는다. 평균 축소는 시제품과 같은 네 번 선형 표본이다.
Texture2D<float4> lowOnly : register(t4);
[numthreads(8,8,1)] void estimate(uint3 id : SV_DispatchThreadID) {
  if(any(id.xy>=Tiles())) return;
  float e=0;
  [loop] for(uint y=0;y<8;y++) [loop] for(uint x=0;x<8;x++) {
    uint2 p=id.xy*8+uint2(x,y); if(any(p>=uint2(W,H))) continue;
    float2 uv=clamp((p+0.5)/S,0.5,LS-0.5)/LS;
    e=max(e,M(atlas.Load(int3(p,0)).rgb-lowOnly.SampleLevel(lin,uv,0).rgb));
  }
  outC[id.xy]=e>tErr?1:0;
}

float4 estimateShrink(float4 p : SV_Position) : SV_Target {
  float2 o=p.xy*S; float d=S*0.25; float4 v=0;
  v+=atlas.SampleLevel(lin,(o+float2(-d,-d))/float2(W,H),0);
  v+=atlas.SampleLevel(lin,(o+float2(d,-d))/float2(W,H),0);
  v+=atlas.SampleLevel(lin,(o+float2(-d,d))/float2(W,H),0);
  v+=atlas.SampleLevel(lin,(o+float2(d,d))/float2(W,H),0); return v*0.25;
}

// W는 이 패스에서 축소 폭(첫 단계 4, 뒤 밉 2). SRV로 선형화한 색을
// 알파로 가중하고 sRGB RTV이면 쓰면서 다시 인코딩한다. 모든 밉에 같은 규칙.
float4 smallReduce(float4 p : SV_Position) : SV_Target {
  uint width,height; atlas.GetDimensions(width,height);
  uint2 origin=uint2(p.xy)*W;
  float3 rgb=0; float alpha=0; uint count=0;
  [loop] for(uint y=0;y<W;y++) [loop] for(uint x=0;x<W;x++) {
    uint2 q=origin+uint2(x,y); if(q.x>=width || q.y>=height) continue;
    float4 v=atlas.Load(int3(q,0)); rgb+=v.rgb*v.a; alpha+=v.a; count++;
  }
  return float4(alpha>0?rgb/alpha:0,alpha/max(count,1));
}
