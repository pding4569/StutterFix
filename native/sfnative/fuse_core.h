#pragma once
// 게임 픽셀 셰이더(DXBC, SM4/5) 여러 개를 한 셰이더로 잇는다. 실행 중에 게임이 GPU 에 넘긴 바이트코드만 쓰고, 파일로 갖고 있지 않는다.
// 앞 셰이더가 8비트 그림에 쓴 값(자르기, 반올림, 다시 0..1)을 그대로 흉내 낸 것이 뒤 셰이더의 "같은 자리 읽기" 결과가 된다.
// 뒤 셰이더가 그 그림을 같은 자리에서만 읽을 때만 이을 수 있다. 모르는 모양은 전부 잇지 않는다.
#include <cstdint>
#include <cstring>
#include <vector>
#include <algorithm>
namespace fuse
{
typedef std::vector<uint32_t> Words;
enum { opAdd=0, opBreak=2, opDiscard=13, opEndLoop=22, opFtou=28, opMad=50, opCustom=53, opMov=54, opRet=62, opRetc=63, opSample=69, opSampleFirst=69, opSampleLast=74, opDiv=14, opMul=56, opRoundNi=65, opUtof=86, opLd=45, opLdMs=46, opResinfo=61,
    dclResource=88, dclCb=89, dclSampler=90, dclIndexRange=91, dclInput=95, dclInputPs=98, dclInputPsSgv=99, dclInputPsSiv=100, dclOutput=101, dclOutputSgv=102, dclOutputSiv=103, dclTemps=104, dclIndexable=105, dclFlags=106 };
enum { tTemp=0, tInput=1, tOutput=2, tIndexable=3, tImm32=4, tImm64=5, tSampler=6, tResource=7, tCb=8, tIcb=9 };

struct Op { uint32_t at, len, code; };      // at: words 안의 자리
struct Shader
{
    bool ok=false; const char* why="empty"; uint32_t version=0; std::vector<uint8_t> isgn, osgn; Words words; std::vector<Op> ops; size_t body=0;   // body: 선언이 아닌 첫 명령의 ops 번호
    uint32_t temps=0, cbs=0, srvs=0, samplers=0, flags=0; bool icb=false, indexable=false; uint32_t cbSize[16]={};
};

// 피연산자 하나를 지나간다. f(type, 토큰 자리, 첫 번호의 자리 또는 -1)
template<class F> static bool Walk(Words& w,size_t end,size_t& i,F&& f)
{
    if(i>=end) return false; const size_t token=i; const uint32_t t=w[i++]; if(t>>31) { while(i<end && w[i]>>31) i++; i++; }   // 확장 토큰(음수·절댓값)
    const uint32_t comps=t&3, type=(t>>12)&0xff, dims=(t>>20)&3; int64_t first=-1;
    if(type==tImm32) { i+=comps==2?4:comps==1?1:0; if(i>end) return false; f(type,token,first); return true; }
    if(type==tImm64) return false;
    for(uint32_t d=0;d<dims;d++)
    {
        const uint32_t rep=(t>>(22+3*d))&7;
        if(rep==0) { if(d==0) first=static_cast<int64_t>(i); i++; }
        else if(rep==2) { if(!Walk(w,end,i,f)) return false; }
        else if(rep==3) { if(d==0) first=static_cast<int64_t>(i); i++; if(!Walk(w,end,i,f)) return false; }
        else return false;
        if(i>end) return false;
    }
    f(type,token,first); return true;
}
static size_t OperandStart(const Words& w,const Op& o) { size_t i=o.at; uint32_t t=w[i++]; while(t>>31) t=w[i++]; return i; }
template<class F> static bool Each(Words& w,const Op& o,F&& f) { size_t i=OperandStart(w,o); const size_t end=o.at+o.len; int n=0; while(i<end) { if(!Walk(w,end,i,[&](uint32_t type,size_t token,int64_t first) { f(n,type,token,first); })) return false; n++; } return i==end; }
static bool IsDcl(uint32_t c) { return (c>=dclResource && c<=dclFlags) || c==opCustom; }

inline Shader Parse(const void* data,size_t size)
{
    Shader s; auto no=[&](const char* why) { s.ok=false; s.why=why; return s; }; auto b=static_cast<const uint8_t*>(data); auto u=[&](size_t at) { uint32_t v; memcpy(&v,b+at,4); return v; };
    if(size<32 || memcmp(b,"DXBC",4) || u(24)>size) return no("container"); const uint32_t chunks=u(28); if(chunks>32 || 32+chunks*4>size) return no("chunks");
    for(uint32_t c=0;c<chunks;c++)
    {
        const uint32_t at=u(32+c*4); if(at+8>size) return no("chunk"); const uint32_t n=u(at+4); if(static_cast<size_t>(at)+8+n>size) return no("chunk size"); const uint8_t* p=b+at+8;
        if(!memcmp(b+at,"ISGN",4)) s.isgn.assign(p,p+n); else if(!memcmp(b+at,"OSGN",4)) s.osgn.assign(p,p+n);
        else if(!memcmp(b+at,"SHDR",4) || !memcmp(b+at,"SHEX",4)) { if(n<8 || !s.words.empty()) return no("code"); s.version=u(at+8); const uint32_t len=u(at+12); if(len<2 || static_cast<size_t>(len)*4>n) return no("code length"); s.words.resize(len-2); memcpy(s.words.data(),p+8,(len-2)*4); }
        else if(!memcmp(b+at,"ISG1",4) || !memcmp(b+at,"OSG1",4) || !memcmp(b+at,"OSG5",4) || !memcmp(b+at,"SFI0",4)) return no("signature kind");
    }
    if(s.version>>16 || s.isgn.empty() || s.osgn.empty() || s.words.empty()) return no("not a pixel shader"); auto& w=s.words; bool inBody=false;
    for(size_t i=0;i<w.size();)
    {
        Op o; o.at=static_cast<uint32_t>(i); o.code=w[i]&0x7ff; o.len=o.code==opCustom?(i+1<w.size()?w[i+1]:0):(w[i]>>24)&0x7f; if(!o.len || i+o.len>w.size()) return no("instruction length");
        const bool d=IsDcl(o.code); if(!d && !inBody) { inBody=true; s.body=s.ops.size(); } else if(d && inBody) return no("declaration in body");
        const size_t a=i+1;
        if(o.code==dclTemps) s.temps=w[a]; else if(o.code==dclFlags) s.flags=w[i]; else if(o.code==opCustom) { if((w[i]>>11)!=3) return no("custom data"); s.icb=true; } else if(o.code==dclIndexable) s.indexable=true; else if(o.code==dclIndexRange) return no("index range");
        else if(o.code==dclResource) { if(((w[a]>>20)&3)!=1 || w[a+1]>31) return no("resource"); s.srvs|=1u<<w[a+1]; }
        else if(o.code==dclSampler) { if(((w[a]>>20)&3)!=1 || w[a+1]>15) return no("sampler"); s.samplers|=1u<<w[a+1]; }
        else if(o.code==dclCb) { if(((w[a]>>20)&3)!=2 || w[a+1]>13) return no("constant buffer"); s.cbs|=1u<<w[a+1]; s.cbSize[w[a+1]]=w[a+2]; }
        else if(o.code==opDiscard) return no("discard");
        s.ops.push_back(o); i+=o.len;
    }
    if(!inBody || s.ops.back().code!=opRet) return no("no ret"); for(size_t k=s.body;k+1<s.ops.size();k++) if(s.ops[k].code==opRet || s.ops[k].code==opRetc) return no("early ret");
    // 출력은 o0 하나만
    int outs=0; for(size_t k=0;k<s.body;k++) { const auto& o=s.ops[k]; if(o.code==dclOutput) { outs++; if(w[o.at+2]!=0) return no("output"); } else if(o.code==dclOutputSgv || o.code==dclOutputSiv) return no("output kind"); } if(outs!=1) return no("outputs");
    s.ok=true; s.why=""; return s;
}

// 이 셰이더가 텍스처 slot 을 같은 자리(v?.xy 그대로, 또는 v?.xy * cb[n].xy + cb[n].zw)에서만 읽는가
struct Tap { bool ok=false; uint32_t input=0; bool scaled=false; uint32_t cb=0, row=0; };   // scaled 면 cb[row] 가 (1,1,0,0) 일 때만 같은 자리
static bool Source(const Words& w,size_t token,uint32_t type,uint32_t swizzle2) { const uint32_t t=w[token]; return !(t>>31) && ((t>>12)&0xff)==type && (t&3)==2 && ((t>>2)&3)==1 && ((t>>4)&0xf)==swizzle2; }   // .xy 를 그대로 고름
inline Tap SamePlace(Shader& s,uint32_t slot)
{
    Tap r; if(!s.ok) return r; auto& w=s.words; bool any=false;
    for(size_t k=s.body;k<s.ops.size();k++)
    {
        const auto& o=s.ops[k]; size_t tok[8]; int64_t idx[8]; uint32_t typ[8]; int n=0; bool uses=false; if(!Each(w,o,[&](int i,uint32_t type,size_t token,int64_t first) { if(i<8) { tok[i]=token; idx[i]=first; typ[i]=type; n=std::max(n,i+1); } if(type==tResource && first>=0 && w[static_cast<size_t>(first)]==slot) uses=true; })) return Tap();
        if(!uses) continue; if(o.code!=opSample || w[o.at]>>31 || n!=4 || typ[2]!=tResource) return Tap();   // 그 밖의 읽기(밉 고르기, 옮겨 읽기, 크기 묻기)는 안 됨
        Tap t; if(Source(w,tok[1],tInput,4)) { t.ok=true; t.input=w[static_cast<size_t>(idx[1])]; }
        else if(Source(w,tok[1],tTemp,4))
        {
            const uint32_t reg=w[static_cast<size_t>(idx[1])];
            for(size_t j=k;j-->s.body;)
            {
                const auto& q=s.ops[j]; size_t qt[8]; int64_t qi[8]; uint32_t ty[8]; int m=0; bool writes=false; if(q.code==21 || q.code==22 || q.code==18 || q.code==23 || q.code==31 || q.code==48 || q.code==76 || q.code==6 || q.code==10) return Tap();   // 갈림길을 건너면 모름
                if(!Each(w,q,[&](int i,uint32_t type,size_t token,int64_t first) { if(i<8) { qt[i]=token; qi[i]=first; ty[i]=type; m=std::max(m,i+1); } })) return Tap();
                for(int i=0;i<std::min(m,2);i++) if(ty[i]==tTemp && ((w[qt[i]]>>2)&3)==0 && (w[qt[i]]&3)==2 && qi[i]>=0 && w[static_cast<size_t>(qi[i])]==reg && (w[qt[i]]>>4&3)) writes=true;   // 첫째(sincos 는 둘째도)가 쓰는 자리: 마스크 방식
                if(!writes) continue;
                if(q.code!=opMad || m!=4 || (w[q.at]>>13&1) || (w[qt[0]]>>4&0xf)!=3 || !Source(w,qt[1],tInput,4)) return Tap();
                auto cb=[&](int i,uint32_t swz) { const uint32_t v=w[qt[i]]; return !(v>>31) && ty[i]==tCb && (v&3)==2 && ((v>>2)&3)==1 && ((v>>4)&0xf)==swz && ((v>>20)&3)==2 && !((v>>22)&0x3f); };
                if(!cb(2,4) || !cb(3,14)) return Tap(); const size_t a=static_cast<size_t>(qi[2]), b=static_cast<size_t>(qi[3]); if(w[a]!=w[b] || w[a+1]!=w[b+1]) return Tap();
                t.ok=true; t.scaled=true; t.input=w[static_cast<size_t>(qi[1])]; t.cb=w[a]; t.row=w[a+1]; break;
            }
        }
        if(!t.ok) return Tap(); if(any && (t.input!=r.input || t.scaled!=r.scaled || t.cb!=r.cb || t.row!=r.row)) return Tap(); r=t; any=true;
    }
    r.ok=any; return r;
}

// 입력 서명: part 의 모든 칸이 big 에 같은 이름·번호·자리로 있는가
inline bool Inside(const std::vector<uint8_t>& part,const std::vector<uint8_t>& big)
{
    auto u=[](const std::vector<uint8_t>& v,size_t at) { uint32_t x=0; if(at+4<=v.size()) memcpy(&x,&v[at],4); return x; }; auto name=[&](const std::vector<uint8_t>& v,uint32_t at) { std::vector<uint8_t> n; while(at<v.size() && v[at]) n.push_back(static_cast<uint8_t>(v[at]>='a' && v[at]<='z'?v[at]-32:v[at])),at++; return n; };
    const uint32_t a=u(part,0), b=u(big,0); if(8+a*24>part.size() || 8+b*24>big.size()) return false;
    for(uint32_t i=0;i<a;i++) { const size_t e=8+i*24; bool found=false; for(uint32_t j=0;j<b && !found;j++) { const size_t g=8+j*24; found=u(part,e+4)==u(big,g+4) && u(part,e+8)==u(big,g+8) && u(part,e+12)==u(big,g+12) && u(part,e+16)==u(big,g+16) && !(part[e+20]&~big[g+20]) && name(part,u(part,e))==name(big,u(big,g)); } if(!found) return false; }
    return true;
}

struct Slot { uint8_t part, slot; };
struct Linked { bool ok=false; const char* why=""; std::vector<uint8_t> bytes; std::vector<Slot> cbs, srvs, samplers; };   // 새 번호 순서대로: 몇째 셰이더의 몇 번이었는지

// 컨테이너 검사값(공개된 DXBC 검사값: 마지막 묶음의 길이 놓는 자리만 다른 MD5)
inline void Digest(const uint8_t* d,size_t size,uint32_t out[4])
{
    static const uint32_t K[64]={0xd76aa478,0xe8c7b756,0x242070db,0xc1bdceee,0xf57c0faf,0x4787c62a,0xa8304613,0xfd469501,0x698098d8,0x8b44f7af,0xffff5bb1,0x895cd7be,0x6b901122,0xfd987193,0xa679438e,0x49b40821,0xf61e2562,0xc040b340,0x265e5a51,0xe9b6c7aa,0xd62f105d,0x02441453,0xd8a1e681,0xe7d3fbc8,0x21e1cde6,0xc33707d6,0xf4d50d87,0x455a14ed,0xa9e3e905,0xfcefa3f8,0x676f02d9,0x8d2a4c8a,0xfffa3942,0x8771f681,0x6d9d6122,0xfde5380c,0xa4beea44,0x4bdecfa9,0xf6bb4b60,0xbebfbc70,0x289b7ec6,0xeaa127fa,0xd4ef3085,0x04881d05,0xd9d4d039,0xe6db99e5,0x1fa27cf8,0xc4ac5665,0xf4292244,0x432aff97,0xab9423a7,0xfc93a039,0x655b59c3,0x8f0ccc92,0xffeff47d,0x85845dd1,0x6fa87e4f,0xfe2ce6e0,0xa3014314,0x4e0811a1,0xf7537e82,0xbd3af235,0x2ad7d2bb,0xeb86d391};
    static const int R[16]={7,12,17,22,5,9,14,20,4,11,16,23,6,10,15,21}; uint32_t s[4]={0x67452301,0xefcdab89,0x98badcfe,0x10325476};
    auto block=[&](const uint8_t* p)
    {
        uint32_t m[16]; memcpy(m,p,64); uint32_t a=s[0],b=s[1],c=s[2],e=s[3];
        for(int i=0;i<64;i++) { uint32_t f; int g; if(i<16) { f=(b&c)|(~b&e); g=i; } else if(i<32) { f=(e&b)|(~e&c); g=(5*i+1)&15; } else if(i<48) { f=b^c^e; g=(3*i+5)&15; } else { f=c^(b|~e); g=(7*i)&15; }
            const uint32_t x=a+f+K[i]+m[g]; const int r=R[(i/16)*4+(i&3)]; a=e; e=c; c=b; b=b+(x<<r|x>>(32-r)); }
        s[0]+=a; s[1]+=b; s[2]+=c; s[3]+=e;
    };
    const uint32_t bits=static_cast<uint32_t>(size*8), tail=bits>>2|1; const size_t full=size/64, left=size%64; for(size_t i=0;i<full;i++) block(d+i*64);
    uint8_t last[64]={}; const uint8_t* rest=d+full*64;
    if(left>=56) { memcpy(last,rest,left); last[left]=0x80; block(last); memset(last,0,64); memcpy(last,&bits,4); memcpy(last+60,&tail,4); block(last); }
    else { memcpy(last,&bits,4); memcpy(last+4,rest,left); last[4+left]=0x80; memcpy(last+60,&tail,4); block(last); }
    memcpy(out,s,16);
}

// parts[0] 은 그대로, parts[i>0] 은 from[i] 번 텍스처가 앞 셰이더의 출력이다(SamePlace 확인은 부르는 쪽이). 모든 중간 그림은 8비트 UNORM
inline Linked Link(const std::vector<Shader*>& parts,const std::vector<uint32_t>& from,uint32_t salt=0)   // salt: 시험용. 결과에 안 쓰이는 명령 하나를 넣어 드라이버가 처음 보는 셰이더로 만든다
{
    Linked r; auto no=[&](const char* why) { r.ok=false; r.why=why; return r; }; if(parts.size()<2) return no("one part"); Words dcl, code; uint32_t temps=0; const Shader* icb=nullptr; uint32_t version=0;
    struct In { uint32_t reg, mask, code, mode; }; std::vector<In> ins; const auto& sig=std::max_element(parts.begin(),parts.end(),[](Shader* a,Shader* b) { return a->isgn.size()<b->isgn.size(); })[0]->isgn; uint32_t link=0;
    for(size_t p=0;p<parts.size();p++)
    {
        Shader s=*parts[p]; if(!s.ok) return no("part"); if(!Inside(s.isgn,sig)) return no("signature"); if(s.flags!=parts[0]->flags) return no("flags"); if(s.indexable) return no("indexable temps"); version=std::max(version,s.version); auto& w=s.words; const bool last=p+1==parts.size();
        uint8_t cb[16], sr[32], sa[16]; memset(cb,255,sizeof(cb)); memset(sr,255,sizeof(sr)); memset(sa,255,sizeof(sa));
        for(uint32_t i=0;i<14;i++) if(s.cbs>>i&1) { cb[i]=static_cast<uint8_t>(r.cbs.size()); r.cbs.push_back({static_cast<uint8_t>(p),static_cast<uint8_t>(i)}); }
        // 앞 그림만 읽던 샘플러는 필요 없다
        uint32_t samplers=0; for(size_t k=s.body;k<s.ops.size();k++) { bool linked=false; uint32_t used=0; if(!Each(w,s.ops[k],[&](int,uint32_t type,size_t,int64_t first) { if(first<0) return; const uint32_t v=w[static_cast<size_t>(first)]; if(type==tResource && p && v==from[p]) linked=true; if(type==tSampler && v<16) used|=1u<<v; })) return no("operands"); if(!linked) samplers|=used; }
        for(uint32_t i=0;i<32;i++) if(s.srvs>>i&1) { if(p && i==from[p]) continue; sr[i]=static_cast<uint8_t>(r.srvs.size()); r.srvs.push_back({static_cast<uint8_t>(p),static_cast<uint8_t>(i)}); }
        for(uint32_t i=0;i<16;i++) if(samplers>>i&1) { sa[i]=static_cast<uint8_t>(r.samplers.size()); r.samplers.push_back({static_cast<uint8_t>(p),static_cast<uint8_t>(i)}); }
        if(r.cbs.size()>14 || r.srvs.size()>32 || r.samplers.size()>16) return no("too many slots"); if(s.icb) { if(icb) return no("two immediate buffers"); icb=parts[p]; }
        const uint32_t base=temps, prev=link; temps+=s.temps; if(!last) { link=temps; temps++; }
        for(size_t k=0;k<s.ops.size();k++)
        {
            Op o=s.ops[k]; Words t(w.begin()+o.at,w.begin()+o.at+o.len);
            if(o.code==dclTemps || o.code==dclFlags || o.code==opCustom) continue; if(o.code==dclOutput) { if(last) dcl.insert(dcl.end(),t.begin(),t.end()); continue; }
            if(o.code==dclCb) { t[2]=cb[t[2]]; dcl.insert(dcl.end(),t.begin(),t.end()); continue; }
            if(o.code==dclResource) { if(sr[t[2]]==255) continue; t[2]=sr[t[2]]; dcl.insert(dcl.end(),t.begin(),t.end()); continue; }
            if(o.code==dclSampler) { if(sa[t[2]]==255) continue; t[2]=sa[t[2]]; dcl.insert(dcl.end(),t.begin(),t.end()); continue; }
            if(o.code==dclInputPs || o.code==dclInputPsSiv || o.code==dclInputPsSgv)
            {
                // 같은 번호를 두 셰이더가 다르게 쓰면 잇지 않는다
                const uint32_t mask=t[1]>>4&0xf; bool merged=false; for(auto& i:ins) if(i.reg==t[2]) { if((i.code&0x7fffff)!=(t[0]&0x7fffff)) return no("inputs"); if(o.code!=dclInputPs && i.mask!=mask) return no("system inputs"); i.mask|=mask; merged=true; } if(!merged) ins.push_back({t[2],mask,t[0],o.code==dclInputPs?0:t[3]}); continue;
            }
            if(k<s.body) return no("declaration"); if(last?false:o.code==opRet) continue;
            Op local={0,o.len,o.code}; bool linked=false; size_t lt=0; bool bad=false;
            if(!Each(t,local,[&](int,uint32_t type,size_t token,int64_t first)
            {
                if(first<0) { if(type==tTemp || type==tOutput || type==tCb || type==tResource || type==tSampler) bad=true; return; } auto& v=t[static_cast<size_t>(first)];
                if(type==tTemp) v+=base; else if(type==tCb) { if(v>15 || cb[v]==255) bad=true; else v=cb[v]; } else if(type==tSampler) { if(v>15) bad=true; else if(sa[v]!=255) v=sa[v]; }
                else if(type==tResource) { if(v>31) bad=true; else if(p && v==from[p]) { linked=true; lt=token; } else v=sr[v]; }
                else if(type==tOutput && !last) { if(v) bad=true; t[token]=(t[token]&~(0xffu<<12))|static_cast<uint32_t>(tTemp)<<12; v=link; }
            })) return no("operands"); if(bad) return no("slot");
            if(linked)
            {
                // sample 받을곳, 자리, t, s  ->  mov 받을곳, 앞 출력(같은 고르기). 받을곳은 지금 temp 이거나(보통) 출력
                if(o.code!=opSample || t[0]>>31) return no("linked read"); size_t i=1; const size_t a=i; if(!Walk(t,t.size(),i,[](uint32_t,size_t,int64_t) {})) return no("operands"); Words m; m.push_back(static_cast<uint32_t>(opMov)|(t[0]&(1u<<13))); m.insert(m.end(),t.begin()+a,t.begin()+i);
                m.push_back((t[lt]&~(0xffu<<12))|static_cast<uint32_t>(tTemp)<<12); m.push_back(prev); m[0]|=static_cast<uint32_t>(m.size())<<24; t=m;
            }
            code.insert(code.end(),t.begin(),t.end());
        }
        if(!last)
        {
            // 8비트 UNORM 에 쓰고 다시 읽은 값. 쓰기: 0..1 로 자르고(NaN 은 0) 소수 12비트로 버린 뒤 255 를 곱해 가까운 정수로(정확히 가운데면 아래로).
            // 읽기: n/255 를 바르게 반올림한 실수 = n/256 + n*(1/255-1/256) (256개 값 전부 확인). GPU 마다 쓰기 규칙이 다를 수 있어 실행 중에 확인하고 쓴다(Rounding)
            const uint32_t src=0x00100e46u, imm=0x00004002u, extra=temps++; auto four=[&](float f) { uint32_t v; memcpy(&v,&f,4); code.push_back(imm); for(int k=0;k<4;k++) code.push_back(v); };
            auto head=[&](uint32_t op,uint32_t len,uint32_t to,uint32_t a) { code.push_back(op|len<<24); code.push_back(0x001000f2u); code.push_back(to); code.push_back(src); code.push_back(a); };
            head(opMov|1u<<13,5,link,link); head(opMul,10,link,link); four(4096.0f); head(opRoundNi,5,link,link); head(opMad,15,link,link); four(255.0f/4096.0f); four(2047.0f/4096.0f); head(opRoundNi,5,link,link);
            head(opMul,10,extra,link); four(1.0f/256.0f); head(opMad,12,link,link); four(static_cast<float>(1.0/255.0-1.0/256.0)); code.push_back(src); code.push_back(extra);
        }
    }
    if(salt) { const Words junk={static_cast<uint32_t>(opMov)|8u<<24,0x001000f2u,temps++,0x00004002u,salt,salt,salt,salt}; code.insert(code.begin(),junk.begin(),junk.end()); }
    Words all; if(parts[0]->flags) all.push_back(parts[0]->flags); if(icb) for(auto& o:icb->ops) if(o.code==opCustom) all.insert(all.end(),icb->words.begin()+o.at,icb->words.begin()+o.at+o.len);
    // 선언 차례: 상수, 샘플러, 텍스처, 입력, 출력, 임시. (dcl 에는 셰이더 차례로 섞여 있어도 된다)
    Words output; { Words rest; for(size_t i=0;i<dcl.size();) { const uint32_t len=dcl[i]>>24&0x7f, c=dcl[i]&0x7ff; auto& to=c==dclOutput?output:rest; to.insert(to.end(),dcl.begin()+i,dcl.begin()+i+len); i+=len; } all.insert(all.end(),rest.begin(),rest.end()); }
    std::sort(ins.begin(),ins.end(),[](const In& a,const In& b) { return a.reg<b.reg; }); for(auto& i:ins) { all.push_back(i.code); all.push_back(0x00101002u|i.mask<<4); all.push_back(i.reg); if((i.code&0x7ff)!=dclInputPs) all.push_back(i.mode); }
    all.insert(all.end(),output.begin(),output.end()); all.push_back(static_cast<uint32_t>(dclTemps)|2u<<24); all.push_back(temps); all.insert(all.end(),code.begin(),code.end());
    const auto& osgn=parts.back()->osgn; const uint32_t words=static_cast<uint32_t>(all.size())+2; auto& b=r.bytes; auto put=[&](uint32_t v) { b.insert(b.end(),reinterpret_cast<uint8_t*>(&v),reinterpret_cast<uint8_t*>(&v)+4); };
    b.insert(b.end(),{'D','X','B','C'}); for(int i=0;i<4;i++) put(0); put(1); put(0); put(3); const uint32_t a0=44, a1=a0+8+static_cast<uint32_t>(sig.size()), a2=a1+8+static_cast<uint32_t>(osgn.size()); put(a0); put(a1); put(a2);
    b.insert(b.end(),{'I','S','G','N'}); put(static_cast<uint32_t>(sig.size())); b.insert(b.end(),sig.begin(),sig.end()); b.insert(b.end(),{'O','S','G','N'}); put(static_cast<uint32_t>(osgn.size())); b.insert(b.end(),osgn.begin(),osgn.end());
    b.insert(b.end(),{'S','H'}); b.insert(b.end(),version>=0x50?std::initializer_list<uint8_t>{'E','X'}:std::initializer_list<uint8_t>{'D','R'}); put(words*4); put(version); put(words); for(uint32_t v:all) put(v);
    const uint32_t size=static_cast<uint32_t>(b.size()); memcpy(&b[24],&size,4); uint32_t h[4]; Digest(b.data()+20,b.size()-20,h); memcpy(&b[4],h,16); r.ok=true; return r;
}
}
