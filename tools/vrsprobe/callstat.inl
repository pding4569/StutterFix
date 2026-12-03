// 시험 전용: 장면 구간에서 유니티가 D3D11 함수를 몇 번 부르는지, 그리기 사이에 무엇이 바뀌는지 센다.
static void** cOrig; static void* cMine[200]; static volatile LONG cArm; static bool cOn; static int cScenes, cScenesWant;
static unsigned long long cN[200]; static unsigned long long cBytes[4];   // UpdateSubresource 바이트, Map 종류
static std::unordered_map<std::string, int> cPattern; static std::string cNow; static std::unordered_map<void*, int> cCb, cCbSize;
#define C_FWD(IDX, NAME, TAG, PARAMS, ARGS) static void STDMETHODCALLTYPE C##NAME PARAMS { cN[IDX]++; if (TAG[0]) cNow += TAG; reinterpret_cast<void(STDMETHODCALLTYPE*) PARAMS>(cOrig[IDX]) ARGS; }
// 한 프레임 기록: 그리기마다 상태와 상수 버퍼 내용
static FILE* cTrace; static ID3D11DeviceContext* cCtx; static std::unordered_map<ID3D11Resource*, void*> cMapped; static std::unordered_map<ID3D11Resource*, std::vector<float>> cData; static int cIdx;
static void CTraceDraw(UINT n, UINT start, INT base)
{
    if (!cTrace) return;
    auto c = cCtx; ID3D11VertexShader* vs; ID3D11PixelShader* ps; ID3D11ShaderResourceView* t[4]; ID3D11Buffer *vc[4], *pc[4], *vb, *ib; UINT st, of, io; DXGI_FORMAT fm; ID3D11SamplerState* sm[2]; ID3D11BlendState* bl; float bf[4]; UINT mask; ID3D11DepthStencilState* ds; UINT sr;
    c->VSGetShader(&vs, nullptr, nullptr); c->PSGetShader(&ps, nullptr, nullptr); c->PSGetShaderResources(0, 4, t); c->VSGetConstantBuffers(0, 4, vc); c->PSGetConstantBuffers(0, 4, pc); c->IAGetVertexBuffers(0, 1, &vb, &st, &of); c->IAGetIndexBuffer(&ib, &fm, &io); c->PSGetSamplers(0, 2, sm); c->OMGetBlendState(&bl, bf, &mask); c->OMGetDepthStencilState(&ds, &sr);
    fprintf(cTrace, "%d\t%u\t%u\t%d\t%p\t%p\t%p\t%p\t%p\t%p\t%p\t%u\t%u\t%p\t%u\t%d\t%p\t%p", cIdx++, n, start, base, (void*)vs, (void*)ps, (void*)t[0], (void*)t[1], (void*)sm[0], (void*)sm[1], (void*)vb, st, of, (void*)ib, io, (int)fm, (void*)bl, (void*)ds);
    for (int k = 0; k < 8; k++) { ID3D11Buffer* b = k < 4 ? vc[k] : pc[k - 4]; unsigned h = 2166136261u; auto it = cData.find(b); if (b && it != cData.end()) for (float f : it->second) { unsigned u; memcpy(&u, &f, 4); h = (h ^ u) * 16777619u; } else h = 0; fprintf(cTrace, "\t%p:%08x", (void*)b, h); }
    fputs("\n", cTrace);
    IUnknown* all[] = { vs, ps, t[0], t[1], t[2], t[3], vc[0], vc[1], vc[2], vc[3], pc[0], pc[1], pc[2], pc[3], vb, ib, sm[0], sm[1], bl, ds }; for (auto u : all) if (u) u->Release();
}
static void CDrawn() { std::string k = cNow; cNow.clear(); if (k.size() > 120) k.resize(120); cPattern[k]++; }
C_FWD(7, VsCb, "v", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11Buffer* const* b), (c, a, n, b))
C_FWD(8, PsSrv, "T", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11ShaderResourceView* const* b), (c, a, n, b))
C_FWD(9, PsSh, "P", (ID3D11DeviceContext* c, ID3D11PixelShader* s, ID3D11ClassInstance* const* i, UINT n), (c, s, i, n))
C_FWD(10, PsSamp, "S", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11SamplerState* const* b), (c, a, n, b))
C_FWD(11, VsSh, "V", (ID3D11DeviceContext* c, ID3D11VertexShader* s, ID3D11ClassInstance* const* i, UINT n), (c, s, i, n))
static void STDMETHODCALLTYPE CDi(ID3D11DeviceContext* c, UINT n, UINT s, INT b) { cN[12]++; CDrawn(); CTraceDraw(n, s, b); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT)>(cOrig[12])(c, n, s, b); }
static void STDMETHODCALLTYPE CD(ID3D11DeviceContext* c, UINT n, UINT s) { cN[13]++; CDrawn(); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT)>(cOrig[13])(c, n, s); }
static HRESULT STDMETHODCALLTYPE CMap(ID3D11DeviceContext* c, ID3D11Resource* r, UINT s, D3D11_MAP t, UINT f, D3D11_MAPPED_SUBRESOURCE* m) { cN[14]++; cNow += t == D3D11_MAP_WRITE_DISCARD ? "M" : (t == D3D11_MAP_WRITE_NO_OVERWRITE ? "o" : "?"); HRESULT h = reinterpret_cast<HRESULT(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, D3D11_MAP, UINT, D3D11_MAPPED_SUBRESOURCE*)>(cOrig[14])(c, r, s, t, f, m); if (cTrace && SUCCEEDED(h)) cMapped[r] = m->pData; return h; }
static void STDMETHODCALLTYPE CUnmap(ID3D11DeviceContext* c, ID3D11Resource* r, UINT s)
{
    if (cTrace)
    {
        auto it = cMapped.find(r); D3D11_RESOURCE_DIMENSION d; r->GetType(&d);
        if (it != cMapped.end() && d == D3D11_RESOURCE_DIMENSION_BUFFER)
        {
            D3D11_BUFFER_DESC b; static_cast<ID3D11Buffer*>(r)->GetDesc(&b);
            if (b.BindFlags & D3D11_BIND_CONSTANT_BUFFER)
            {
                std::vector<float> v(b.ByteWidth / 4); memcpy(v.data(), it->second, b.ByteWidth); std::string o = "#cb " + std::to_string(reinterpret_cast<size_t>(r)) + " " + std::to_string(b.ByteWidth); auto& old = cData[r];
                for (size_t i = 0; i < v.size(); i++) if (old.size() != v.size() || memcmp(&old[i], &v[i], 4)) { char q[48]; sprintf_s(q, " %zu=%g", i, v[i]); if (o.size() < 1500) o += q; }
                fprintf(cTrace, "%s\n", o.c_str()); old = v;
            }
            else fprintf(cTrace, "#buf %p %u bind %u\n", (void*)r, b.ByteWidth, b.BindFlags);
        }
    }
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT)>(cOrig[15])(c, r, s);
}
C_FWD(16, PsCb, "p", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11Buffer* const* b), (c, a, n, b))
C_FWD(17, Il, "L", (ID3D11DeviceContext* c, ID3D11InputLayout* l), (c, l))
C_FWD(18, Vb, "b", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11Buffer* const* b, const UINT* s, const UINT* o), (c, a, n, b, s, o))
C_FWD(19, Ib, "i", (ID3D11DeviceContext* c, ID3D11Buffer* b, DXGI_FORMAT f, UINT o), (c, b, f, o))
static void STDMETHODCALLTYPE CDii(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, INT b, UINT si) { cN[20]++; CDrawn(); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT)>(cOrig[20])(c, n, i, s, b, si); }
static void STDMETHODCALLTYPE CDis(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, UINT si) { cN[21]++; CDrawn(); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT)>(cOrig[21])(c, n, i, s, si); }
C_FWD(24, Topo, "t", (ID3D11DeviceContext* c, D3D11_PRIMITIVE_TOPOLOGY t), (c, t))
C_FWD(25, VsSrv, "w", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11ShaderResourceView* const* b), (c, a, n, b))
C_FWD(35, Blend, "B", (ID3D11DeviceContext* c, ID3D11BlendState* s, const FLOAT* f, UINT m), (c, s, f, m))
C_FWD(36, Depth, "D", (ID3D11DeviceContext* c, ID3D11DepthStencilState* s, UINT r), (c, s, r))
C_FWD(43, Rs, "R", (ID3D11DeviceContext* c, ID3D11RasterizerState* s), (c, s))
C_FWD(44, Vp, "x", (ID3D11DeviceContext* c, UINT n, const D3D11_VIEWPORT* v), (c, n, v))
C_FWD(45, Sc, "y", (ID3D11DeviceContext* c, UINT n, const D3D11_RECT* v), (c, n, v))
static void CbInfo(ID3D11Resource* r) { D3D11_RESOURCE_DIMENSION d; r->GetType(&d); if (d == D3D11_RESOURCE_DIMENSION_BUFFER) { D3D11_BUFFER_DESC b; static_cast<ID3D11Buffer*>(r)->GetDesc(&b); cBytes[0] += b.ByteWidth; cNow += std::to_string(b.ByteWidth / 16); cCb[r]++; cCbSize[r] = b.ByteWidth; } else cNow += "tex"; }
static void STDMETHODCALLTYPE CUpd(ID3D11DeviceContext* c, ID3D11Resource* r, UINT s, const D3D11_BOX* b, const void* p, UINT rp, UINT dp) { cN[48]++; cNow += "U"; CbInfo(r); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, const D3D11_BOX*, const void*, UINT, UINT)>(cOrig[48])(c, r, s, b, p, rp, dp); }
static void STDMETHODCALLTYPE CUpd1(ID3D11DeviceContext* c, ID3D11Resource* r, UINT s, const D3D11_BOX* b, const void* p, UINT rp, UINT dp, UINT f) { cN[116]++; cNow += "u"; CbInfo(r); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, const D3D11_BOX*, const void*, UINT, UINT, UINT)>(cOrig[116])(c, r, s, b, p, rp, dp, f); }
C_FWD(119, VsCb1, "[v1]", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11Buffer* const* b, const UINT* f, const UINT* k), (c, a, n, b, f, k))
C_FWD(123, PsCb1, "[p1]", (ID3D11DeviceContext* c, UINT a, UINT n, ID3D11Buffer* const* b, const UINT* f, const UINT* k), (c, a, n, b, f, k))

static void CallStat(bool begin)
{
    if (begin)
    {
        if (cScenesWant <= 0) return;
        void*** o = reinterpret_cast<void***>(context); cOrig = *o; memcpy(cMine, cOrig, sizeof(cMine)); cNow.clear();
        cMine[7] = (void*)CVsCb; cMine[8] = (void*)CPsSrv; cMine[9] = (void*)CPsSh; cMine[10] = (void*)CPsSamp; cMine[11] = (void*)CVsSh; cMine[12] = (void*)CDi; cMine[13] = (void*)CD; cMine[14] = (void*)CMap; cMine[15] = (void*)CUnmap; cMine[16] = (void*)CPsCb; cMine[17] = (void*)CIl; cMine[18] = (void*)CVb; cMine[19] = (void*)CIb;
        cMine[20] = (void*)CDii; cMine[21] = (void*)CDis; cMine[24] = (void*)CTopo; cMine[25] = (void*)CVsSrv; cMine[35] = (void*)CBlend; cMine[36] = (void*)CDepth; cMine[43] = (void*)CRs; cMine[44] = (void*)CVp; cMine[45] = (void*)CSc; cMine[48] = (void*)CUpd; cMine[116] = (void*)CUpd1; cMine[119] = (void*)CVsCb1; cMine[123] = (void*)CPsCb1;
        *o = cMine; cOn = true; cCtx = context; if (cScenesWant == 1) { fopen_s(&cTrace, "E:/StutterFixWork/vrsprobe/trace.tsv", "w"); cData.clear(); cMapped.clear(); cIdx = 0; } return;
    }
    if (!cOn) return;
    void*** o = reinterpret_cast<void***>(context); if (*o == cMine) *o = cOrig; cOn = false; cScenes++; if (cTrace) { fclose(cTrace); cTrace = nullptr; }
    if (--cScenesWant > 0) return;
    FILE* f = nullptr; fopen_s(&f, "E:/StutterFixWork/vrsprobe/callstat.txt", "w"); if (!f) return;
    static const struct { int i; const char* n; } names[] = { {7,"VSSetConstantBuffers"},{8,"PSSetShaderResources"},{9,"PSSetShader"},{10,"PSSetSamplers"},{11,"VSSetShader"},{12,"DrawIndexed"},{13,"Draw"},{14,"Map"},{16,"PSSetConstantBuffers"},{17,"IASetInputLayout"},{18,"IASetVertexBuffers"},{19,"IASetIndexBuffer"},{20,"DrawIndexedInstanced"},{21,"DrawInstanced"},{24,"IASetTopology"},{25,"VSSetShaderResources"},{35,"OMSetBlendState"},{36,"OMSetDepthStencil"},{43,"RSSetState"},{44,"RSSetViewports"},{45,"RSSetScissor"},{48,"UpdateSubresource"},{116,"UpdateSubresource1"},{119,"VSSetConstantBuffers1"},{123,"PSSetConstantBuffers1"} };
    fprintf(f, "scenes %d, updated bytes/scene %.0f\n", cScenes, cBytes[0] / (double)cScenes);
    for (auto& n : names) fprintf(f, "%s\t%.1f\n", n.n, cN[n.i] / (double)cScenes);
    std::vector<std::pair<int, std::string>> v; for (auto& k : cPattern) v.push_back({ k.second, k.first }); std::sort(v.begin(), v.end(), [](auto& a, auto& b) { return a.first > b.first; });
    fprintf(f, "patterns (calls before each draw)\n"); for (size_t i = 0; i < v.size() && i < 50; i++) fprintf(f, "%.2f\t%s\n", v[i].first / (double)cScenes, v[i].second.c_str());
    fprintf(f, "constant buffers (updates/scene, bytes)\n"); for (auto& k : cCb) if (k.second / cScenes > 3) fprintf(f, "%p\t%.1f\t%d\n", k.first, k.second / (double)cScenes, cCbSize[k.first]);
    fclose(f); memset(cN, 0, sizeof(cN)); cBytes[0] = 0; cPattern.clear(); cCb.clear(); cScenes = 0;
}
extern "C" __declspec(dllexport) void __stdcall call_stat(int scenes) { cScenesWant = scenes; }
