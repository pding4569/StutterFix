struct SpSave
{
    ID3D11RenderTargetView* rtv[8]; ID3D11DepthStencilView* dsv; ID3D11VertexShader* vs; ID3D11PixelShader* ps; ID3D11GeometryShader* gs; ID3D11HullShader* hs; ID3D11DomainShader* ds; ID3D11ComputeShader* cs;
    ID3D11ClassInstance* classes[6][256]; UINT nc[6];
    ID3D11ShaderResourceView *psSrv[8], *csSrv[6]; ID3D11Buffer *psCb, *csCb; ID3D11UnorderedAccessView* csUav; ID3D11SamplerState *psSm, *csSm; ID3D11InputLayout* il; D3D11_PRIMITIVE_TOPOLOGY topo;
    ID3D11RasterizerState* rs; ID3D11BlendState* bs; float bf[4]; UINT sm; ID3D11DepthStencilState* dss; UINT sref; UINT nvp, nsc; D3D11_VIEWPORT vp[16]; D3D11_RECT sc[16];
    void Get()
    {
        ID3D11DeviceContext* c = context; c->OMGetRenderTargets(8, rtv, &dsv);
        for(auto& n:nc) n=256;
        c->VSGetShader(&vs,classes[0],&nc[0]); c->PSGetShader(&ps,classes[1],&nc[1]); c->GSGetShader(&gs,classes[2],&nc[2]);
        c->HSGetShader(&hs,classes[3],&nc[3]); c->DSGetShader(&ds,classes[4],&nc[4]); c->CSGetShader(&cs,classes[5],&nc[5]); c->PSGetShaderResources(0, 8, psSrv); c->CSGetShaderResources(0, 6, csSrv);
        c->PSGetConstantBuffers(0, 1, &psCb); c->CSGetConstantBuffers(0, 1, &csCb); c->CSGetUnorderedAccessViews(0, 1, &csUav); c->PSGetSamplers(0, 1, &psSm); c->CSGetSamplers(0, 1, &csSm); c->IAGetInputLayout(&il); c->IAGetPrimitiveTopology(&topo);
        c->RSGetState(&rs); c->OMGetBlendState(&bs, bf, &sm); c->OMGetDepthStencilState(&dss, &sref); nvp = nsc = 16; c->RSGetViewports(&nvp, vp); c->RSGetScissorRects(&nsc, sc);
    }
    void Put()
    {
        ID3D11DeviceContext* c = context; ID3D11UnorderedAccessView* nu = nullptr; c->CSSetUnorderedAccessViews(0, 1, &nu, nullptr); ID3D11ShaderResourceView* ns[6] = {}; ID3D11ShaderResourceView* emptyPS[8]={}; c->PSSetShaderResources(0, 8, emptyPS); c->CSSetShaderResources(0, 6, ns);
        c->OMSetRenderTargets(8, rtv, dsv); c->VSSetShader(vs,classes[0],nc[0]); c->PSSetShader(ps,classes[1],nc[1]); c->GSSetShader(gs,classes[2],nc[2]); c->HSSetShader(hs,classes[3],nc[3]); c->DSSetShader(ds,classes[4],nc[4]); c->CSSetShader(cs,classes[5],nc[5]);
        c->PSSetShaderResources(0, 8, psSrv); c->CSSetShaderResources(0, 6, csSrv); c->PSSetConstantBuffers(0, 1, &psCb); c->CSSetConstantBuffers(0, 1, &csCb); c->CSSetUnorderedAccessViews(0, 1, &csUav, nullptr);
        c->PSSetSamplers(0, 1, &psSm); c->CSSetSamplers(0, 1, &csSm); c->IASetInputLayout(il); c->IASetPrimitiveTopology(topo); c->RSSetState(rs); c->OMSetBlendState(bs, bf, sm); c->OMSetDepthStencilState(dss, sref); if (nvp) c->RSSetViewports(nvp, vp); if (nsc) c->RSSetScissorRects(nsc, sc);
        for(auto& r:rtv) Drop(r);
        for(UINT stage=0;stage<6;stage++) for(UINT i=0;i<nc[stage];i++) Drop(classes[stage][i]);
        Drop(dsv); Drop(vs); Drop(ps); Drop(gs); Drop(hs); Drop(ds); Drop(cs); for (auto& x : psSrv) Drop(x); for (auto& x : csSrv) Drop(x); Drop(psCb); Drop(csCb); Drop(csUav); Drop(il); Drop(psSm); Drop(csSm); Drop(rs); Drop(bs); Drop(dss);
    }
};


static void TwoPass(ID3D11PixelShader* ps, float x, float y, float w, float h, ID3D11Buffer* cb=nullptr)
{
    ID3D11DeviceContext* c = context; D3D11_VIEWPORT v = { x, y, w, h, 0, 1 };
    c->RSSetViewports(1, &v); c->IASetInputLayout(nullptr); c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); c->RSSetState(tRs);
    c->VSSetShader(tVs, nullptr, 0); c->GSSetShader(nullptr, nullptr, 0); c->HSSetShader(nullptr, nullptr, 0); c->DSSetShader(nullptr, nullptr, 0); c->PSSetShader(ps, nullptr, 0);
    ID3D11Buffer* constants=cb?cb:tCb; c->PSSetConstantBuffers(0, 1, &constants); c->PSSetSamplers(0, 1, &tLin); c->Draw(3, 0);
}

// ---- 그리기 가로채기 (장면 구간에서만) ----
static void** tOrig; static void* tMine[512];
static bool tActive, tBusy, tBound;     // 장면 중, 우리 자신의 그리기 중, 지금 대상이 아틀라스인가
static bool tVpKnown, tAtLow; static UINT tNvp, tNsc; static D3D11_VIEWPORT tVp[16], tLowVp[16]; static D3D11_RECT tSc[16], tLowSc[16];
typedef void(STDMETHODCALLTYPE* PfSrv)(ID3D11DeviceContext*, UINT, UINT, ID3D11ShaderResourceView* const*);
typedef void(STDMETHODCALLTYPE* PfVp)(ID3D11DeviceContext*, UINT, const D3D11_VIEWPORT*);
typedef void(STDMETHODCALLTYPE* PfSc)(ID3D11DeviceContext*, UINT, const D3D11_RECT*);
typedef void(STDMETHODCALLTYPE* PfRt)(ID3D11DeviceContext*, UINT, ID3D11RenderTargetView* const*, ID3D11DepthStencilView*);

static void TwoSide(ID3D11DeviceContext* c, bool low)
{
    if (!tVpKnown)
    {
        tNvp = tNsc = 16; c->RSGetViewports(&tNvp, tVp); c->RSGetScissorRects(&tNsc, tSc);
        float k = 1.0f / tp.S;
        for (UINT i = 0; i < tNvp; i++) { tLowVp[i] = tVp[i]; tLowVp[i].TopLeftX *= k; tLowVp[i].TopLeftY = tVp[i].TopLeftY * k + tp.Y0; tLowVp[i].Width *= k; tLowVp[i].Height *= k; }
        for (UINT i = 0; i < tNsc; i++) { tLowSc[i].left = tSc[i].left / (LONG)tp.S; tLowSc[i].top = tSc[i].top / (LONG)tp.S + tp.Y0; tLowSc[i].right = (tSc[i].right + tp.S - 1) / tp.S; tLowSc[i].bottom = (tSc[i].bottom + tp.S - 1) / tp.S + tp.Y0; }
        tVpKnown = true; tAtLow = false;
    }
    SmallBind(low);
    if (low == tAtLow) return;
    reinterpret_cast<PfVp>(tOrig[44])(c, tNvp, low ? tLowVp : tVp);
    if (tNsc) reinterpret_cast<PfSc>(tOrig[45])(c, tNsc, low ? tLowSc : tSc);
    tAtLow = low;

}
// 번갈아 그려 뷰포트 바꾸기를 그리기마다 한 번으로 (각 쪽의 그리기 순서는 그대로)
#define TWO_DRAW(CALL) \
    if (!tActive || tBusy || !tBound) { CALL; return; } \
    tDrawCount++; { TwoSide(c, tAtLow && tVpKnown); CALL; TwoSide(c, !tAtLow); CALL; SmallBind(false); }
static void STDMETHODCALLTYPE TwoDrawIndexed(ID3D11DeviceContext* c, UINT n, UINT s, INT b) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT)>(tOrig[12]); TWO_DRAW(f(c, n, s, b)) }
static void STDMETHODCALLTYPE TwoDraw(ID3D11DeviceContext* c, UINT n, UINT s) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT)>(tOrig[13]); TWO_DRAW(f(c, n, s)) }
static void STDMETHODCALLTYPE TwoDrawIndexedInstanced(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, INT b, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT)>(tOrig[20]); TWO_DRAW(f(c, n, i, s, b, si)) }
static void STDMETHODCALLTYPE TwoDrawInstanced(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT)>(tOrig[21]); TWO_DRAW(f(c, n, i, s, si)) }
static void STDMETHODCALLTYPE TwoDrawAuto(ID3D11DeviceContext* c) { auto f=reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*)>(tOrig[38]); TWO_DRAW(f(c)) }
static void STDMETHODCALLTYPE TwoDrawIndexedIndirect(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT o) { auto f=reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,UINT)>(tOrig[39]); TWO_DRAW(f(c,b,o)) }
static void STDMETHODCALLTYPE TwoDrawIndirect(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT o) { auto f=reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*,ID3D11Buffer*,UINT)>(tOrig[40]); TWO_DRAW(f(c,b,o)) }
static void STDMETHODCALLTYPE TwoResources(ID3D11DeviceContext* c,UINT start,UINT count,ID3D11ShaderResourceView* const* views) {
    if(tActive && !tBusy) SmallBind(false);
    reinterpret_cast<PfSrv>(tOrig[8])(c,start,count,views);
    if(tActive && !tBusy) SmallSet(start,count,views);
}
static void STDMETHODCALLTYPE TwoViewports(ID3D11DeviceContext* c, UINT n, const D3D11_VIEWPORT* v) { if (tActive && !tBusy) { if (tVpKnown && tAtLow) TwoSide(c, false); tVpKnown = false; } reinterpret_cast<PfVp>(tOrig[44])(c, n, v); }
static void STDMETHODCALLTYPE TwoScissors(ID3D11DeviceContext* c, UINT n, const D3D11_RECT* r) { if (tActive && !tBusy) { if (tVpKnown && tAtLow) TwoSide(c, false); tVpKnown = false; } reinterpret_cast<PfSc>(tOrig[45])(c, n, r); }
static void STDMETHODCALLTYPE TwoTargets(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView* const* r, ID3D11DepthStencilView* d)
{
    auto f = reinterpret_cast<PfRt>(tOrig[33]);
    if (tActive && !tBusy)
    {
        if (tVpKnown && tAtLow) TwoSide(c, false);
        bool ours = false;
        if (n >= 1 && r && r[0]) { ID3D11Resource* res = nullptr; r[0]->GetResource(&res); ours = res == tCam; res->Release(); }
        tBound = ours; tVpKnown = false;
        if (ours) { tRebindCount++; f(c, 1, &tAtlasR, tDepthV); return; }
        tForeign++;
    }
    f(c, n, r, d);
}
static void TwoCompose();
static void STDMETHODCALLTYPE TwoCopyRegion(ID3D11DeviceContext* c, ID3D11Resource* d, UINT ds, UINT x, UINT y, UINT z, ID3D11Resource* s, UINT ss, const D3D11_BOX* b)
{ if (tActive && !tBusy && s == tCam) { tGrabCount++; TwoCompose(); } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, UINT, UINT, UINT, ID3D11Resource*, UINT, const D3D11_BOX*)>(tOrig[46])(c, d, ds, x, y, z, s, ss, b); }
static void STDMETHODCALLTYPE TwoCopy(ID3D11DeviceContext* c, ID3D11Resource* d, ID3D11Resource* s)
{ if (tActive && !tBusy && s == tCam) { tGrabCount++; TwoCompose(); } reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, ID3D11Resource*)>(tOrig[47])(c, d, s); }

static bool TwoHook(bool on)
{
    void*** object=reinterpret_cast<void***>(context);
    if(!on) { if(tOrig && *object==tMine) *object=tOrig; tOrig=nullptr; return true; }
    tOrig=*object; SIZE_T copied=0;
    while(copied<sizeof(tMine)) {
        MEMORY_BASIC_INFORMATION m={}; auto p=reinterpret_cast<unsigned char*>(tOrig)+copied;
        if(!VirtualQuery(p,&m,sizeof(m)) || m.State!=MEM_COMMIT || (m.Protect&(PAGE_GUARD|PAGE_NOACCESS)) || !(m.Protect&(PAGE_READONLY|PAGE_READWRITE|PAGE_WRITECOPY|PAGE_EXECUTE_READ|PAGE_EXECUTE_READWRITE|PAGE_EXECUTE_WRITECOPY))) break;
        SIZE_T n=std::min<SIZE_T>(sizeof(tMine)-copied,reinterpret_cast<unsigned char*>(m.BaseAddress)+m.RegionSize-p);
        memcpy(reinterpret_cast<unsigned char*>(tMine)+copied,p,n); copied+=n;
    }
    if(copied<115*sizeof(void*)) { tOrig=nullptr; return false; }
    tMine[8]=reinterpret_cast<void*>(&TwoResources);
    tMine[12]=reinterpret_cast<void*>(&TwoDrawIndexed); tMine[13]=reinterpret_cast<void*>(&TwoDraw);
    tMine[20]=reinterpret_cast<void*>(&TwoDrawIndexedInstanced); tMine[21]=reinterpret_cast<void*>(&TwoDrawInstanced);
    tMine[38]=reinterpret_cast<void*>(&TwoDrawAuto); tMine[39]=reinterpret_cast<void*>(&TwoDrawIndexedIndirect); tMine[40]=reinterpret_cast<void*>(&TwoDrawIndirect);
    tMine[33]=reinterpret_cast<void*>(&TwoTargets); tMine[44]=reinterpret_cast<void*>(&TwoViewports); tMine[45]=reinterpret_cast<void*>(&TwoScissors);
    tMine[46]=reinterpret_cast<void*>(&TwoCopyRegion); tMine[47]=reinterpret_cast<void*>(&TwoCopy);
    *object=tMine; return true;
}

// 아틀라스 -> camRT. 장면 중간(GrabPass)에도 부른다
static void TwoCompose()
{
    SmallBind(false);
    tBusy = true;
    if (tVpKnown && tAtLow) TwoSide(context, false);
    SpSave s = {}; s.Get(); ID3D11DeviceContext* c = context;
    c->OMSetRenderTargets(0,nullptr,nullptr);
    if(tp.mode==2) { D3D11_BOX b={0,0,0,tp.W,tp.H,1}; c->CopySubresourceRegion(tCam,0,0,0,0,tAtlas,0,&b); }
    else {
        c->OMSetRenderTargets(1,&tCamR,nullptr); c->OMSetBlendState(tOpaque,nullptr,0xffffffff); c->OMSetDepthStencilState(tDsOff,0);
        ID3D11ShaderResourceView* f[3]={tAtlasS,tClsS,nullptr}; c->PSSetShaderResources(0,3,f);
        TwoPass(tCompose,0,0,static_cast<float>(tp.W),static_cast<float>(tp.H));
    }
    s.Put(); tBusy = false;
}

