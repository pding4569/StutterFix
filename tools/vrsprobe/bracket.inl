// 시험 전용: "두 바탕 증명". 장면의 k 번째 그리기부터만 검정 바탕과 흰 바탕에 각각 그린다. 섞기는 아래 색에 대해 단조라서
// 두 결과가 같은 픽셀은 k 앞의 층이 무엇이든 최종 값이 같다(반올림 포함). 칸(8x8)마다 최대 차이와 칠한 횟수(스텐실)를 적는다.
struct BkDraw { int kind; UINT n, inst; D3D11_BLEND_DESC bl; bool hasBl; D3D11_DEPTH_STENCIL_DESC ds; bool hasDs; void* ps; void* tex; UINT tw, th; int tf; ID3D11Query* q; UINT64 psInv, prims; int grabsBefore; };
static std::vector<BkDraw> bkDraws; static std::vector<int> bkStart;
static int bkPhase, bkAt, bkSteps = 32, bkIndex, bkGrabs, bkBad, bkForeign, bkCountDiff; static UINT bkW, bkH;   // 단계: 0 쉼, 1 통계, 2 원본, 3 검정, 4 흰색, 5 횟수, 6 그리기 하나씩
static char bkDir[512]; static volatile LONG bkDone = 1;
static ID3D11Texture2D *bkRt, *bkDs, *bkStage, *bkDsStage; static ID3D11RenderTargetView *bkRtv, *bkCamR; static ID3D11DepthStencilView *bkDsv, *bkCamD; static ID3D11Resource* bkCam;
static DXGI_FORMAT bkDsFormat; static void** bkOrig; static void* bkMine[160]; static bool bkActive, bkBound, bkBusy;
static std::unordered_map<ID3D11DepthStencilState*, ID3D11DepthStencilState*> bkCounting; static ID3D11DepthStencilState* bkCountNull;
static std::vector<unsigned char> bkBase, bkBlack; static FILE* bkFile;
static ID3D11Texture2D* bkIso; static ID3D11RenderTargetView* bkIsoV; static FILE *bkEachFile, *bkEachTsv;

static ID3D11DepthStencilState* BkCountState(ID3D11DepthStencilState* s)
{
    if (!s && bkCountNull) return bkCountNull;
    auto it = bkCounting.find(s); if (it != bkCounting.end()) return it->second;
    D3D11_DEPTH_STENCIL_DESC d = {}; if (s) s->GetDesc(&d); else { d.DepthEnable = TRUE; d.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL; d.DepthFunc = D3D11_COMPARISON_LESS; }
    d.StencilEnable = TRUE; d.StencilReadMask = d.StencilWriteMask = 0xff;
    D3D11_DEPTH_STENCILOP_DESC o = { D3D11_STENCIL_OP_KEEP, D3D11_STENCIL_OP_KEEP, D3D11_STENCIL_OP_INCR_SAT, D3D11_COMPARISON_ALWAYS }; d.FrontFace = d.BackFace = o;
    ID3D11DepthStencilState* r = nullptr; device->CreateDepthStencilState(&d, &r); if (s) { s->AddRef(); bkCounting[s] = r; } else bkCountNull = r; return r;
}
// 잘라 그리기 상한: 필요한 칸만 가위 사각형으로 나눠 같은 그리기를 부른다(기하·보간이 그대로라 남은 픽셀은 비트까지 같다).
// merge: 사각형 하나를 더 부르는 비용을 픽셀 수로 친 값. 합쳐서 늘어나는 면적이 이보다 작으면 합친다
struct BkCut { int cell; bool hide; int merge; }; static const BkCut bkCuts[] = { {0, false, 0}, {32, false, 8000}, {32, false, 24000}, {32, false, 72000}, {32, true, 8000}, {32, true, 24000}, {32, true, 72000} }; static const int bkCutN = 7, bkCutRounds = 14;
static std::vector<std::vector<unsigned char>> bkLo, bkUse; static std::vector<std::vector<D3D11_RECT>> bkRects[bkCutN]; static std::vector<char> bkWhole; static double bkCutUs[bkCutN][bkCutRounds]; static UINT64 bkCutDiff[bkCutN]; static int bkCutMax[bkCutN];
static ID3D11Query *bkTs0, *bkTs1, *bkTsD; static std::unordered_map<ID3D11RasterizerState*, ID3D11RasterizerState*> bkCutRs;
static void BkCutPlan()
{
    UINT tw = (bkW + 7) / 8, th = (bkH + 7) / 8; int n = static_cast<int>(bkUse.size()); bkWhole.assign(n, 0);
    std::vector<std::vector<unsigned char>> seen = bkUse; std::vector<float> tr(tw * th, 1.0f); int g = n ? bkDraws[n - 1].grabsBefore : 0;
    for (int i = n - 1; i >= 0; i--)
    {
        auto& d = bkDraws[i]; auto& r = d.bl.RenderTarget[0]; bool on = d.hasBl && r.BlendEnable, over = on && r.SrcBlend == D3D11_BLEND_ONE && r.DestBlend == D3D11_BLEND_INV_SRC_ALPHA && r.BlendOp == D3D11_BLEND_OP_ADD, add = on && r.DestBlend == D3D11_BLEND_ONE && r.BlendOp == D3D11_BLEND_OP_ADD;
        auto keeps = [](const D3D11_DEPTH_STENCILOP_DESC& o) { return o.StencilFailOp == D3D11_STENCIL_OP_KEEP && o.StencilDepthFailOp == D3D11_STENCIL_OP_KEEP && o.StencilPassOp == D3D11_STENCIL_OP_KEEP; };
        bool writes = !d.hasDs || (d.ds.DepthEnable && d.ds.DepthWriteMask) || (d.ds.StencilEnable && d.ds.StencilWriteMask && !(keeps(d.ds.FrontFace) && keeps(d.ds.BackFace))); if (!(over || add) || writes) bkWhole[i] = 1;
        if (d.grabsBefore != g) { g = d.grabsBefore; std::fill(tr.begin(), tr.end(), 1.0f); }   // 화면을 다시 읽는 그리기보다 앞은 가리지 않는다
        for (UINT t = 0; t < tw * th; t++) { if (tr[t] * 255.0f < 1.0f) seen[i][t] = 0; if (over) tr[t] *= 1.0f - bkLo[i][t] / 255.0f; }
    }
    for (int k = 1; k < bkCutN; k++)
    {
        int m = bkCuts[k].cell / 8; UINT cw = (tw + m - 1) / m, ch = (th + m - 1) / m; bkRects[k].assign(n, {}); size_t total = 0; int most = 0;
        for (int i = 0; i < n; i++)
        {
            if (bkWhole[i]) continue; auto& u = bkCuts[k].hide ? seen[i] : bkUse[i]; std::vector<unsigned char> c(cw * ch, 0); for (UINT y = 0; y < th; y++) for (UINT x = 0; x < tw; x++) if (u[y * tw + x]) c[(y / m) * cw + x / m] = 1;
            auto& out = bkRects[k][i];
            for (UINT y = 0; y < ch; y++) for (UINT x = 0; x < cw; x++)
            {
                if (!c[y * cw + x]) continue; UINT e = x; while (e < cw && c[y * cw + e]) e++; UINT f = y + 1;
                for (; f < ch; f++) { bool ok = true; for (UINT q = x; q < e && ok; q++) ok = c[f * cw + q] != 0; if (!ok) break; }
                for (UINT yy = y; yy < f; yy++) for (UINT q = x; q < e; q++) c[yy * cw + q] = 0;
                out.push_back({ static_cast<LONG>(x * m * 8), static_cast<LONG>(y * m * 8), static_cast<LONG>(e * m * 8), static_cast<LONG>(f * m * 8) });
            }
            // 합치기: 두 사각형을 감싸는 사각형으로 바꿨을 때 늘어나는 면적이 merge 보다 작은 쌍을 가장 이득인 것부터
            auto area = [](const D3D11_RECT& q) { return static_cast<LONGLONG>(q.right - q.left) * (q.bottom - q.top); };
            while (out.size() > 1)
            {
                LONGLONG best = bkCuts[k].merge; size_t ba = 0, bb = 0; bool have = false;
                for (size_t a = 0; a < out.size(); a++) for (size_t z = a + 1; z < out.size(); z++) { D3D11_RECT u2 = { std::min<LONG>(out[a].left, out[z].left), std::min<LONG>(out[a].top, out[z].top), std::max<LONG>(out[a].right, out[z].right), std::max<LONG>(out[a].bottom, out[z].bottom) }; LONGLONG grow = area(u2) - area(out[a]) - area(out[z]); if (grow < best) { best = grow; ba = a; bb = z; have = true; } }
                if (!have) break;
                D3D11_RECT u2 = { std::min<LONG>(out[ba].left, out[bb].left), std::min<LONG>(out[ba].top, out[bb].top), std::max<LONG>(out[ba].right, out[bb].right), std::max<LONG>(out[ba].bottom, out[bb].bottom) };
                out.erase(out.begin() + bb); out.erase(out.begin() + ba);
                // 감싼 사각형과 겹치는 것이 남으면 두 번 칠하게 되므로 모두 흡수한다
                for (bool again = true; again;) { again = false; for (size_t q = 0; q < out.size(); q++) if (out[q].left < u2.right && out[q].right > u2.left && out[q].top < u2.bottom && out[q].bottom > u2.top) { u2 = { std::min<LONG>(u2.left, out[q].left), std::min<LONG>(u2.top, out[q].top), std::max<LONG>(u2.right, out[q].right), std::max<LONG>(u2.bottom, out[q].bottom) }; out.erase(out.begin() + q); again = true; break; } }
                out.push_back(u2);
            }
            total += out.size(); most = std::max<int>(most, static_cast<int>(out.size()));
        }
        fprintf(bkFile, "# cut %d cell %d merge %d hide %d rects %zu most %d\n", k, bkCuts[k].cell, bkCuts[k].merge, bkCuts[k].hide, total, most);
    }
    int whole = 0; for (char w : bkWhole) whole += w; fprintf(bkFile, "# cut whole draws %d\n", whole);
}
template <class F> static void BkCutDraw(ID3D11DeviceContext* c, int i, F call)
{
    int k = bkAt % bkCutN; if (k == 0 || i >= static_cast<int>(bkWhole.size()) || bkWhole[i]) { call(); return; }
    auto& v = bkRects[k][i]; if (v.empty()) return;
    ID3D11RasterizerState* s = nullptr; c->RSGetState(&s); auto it = bkCutRs.find(s); ID3D11RasterizerState* on;
    if (it != bkCutRs.end()) on = it->second;
    else { D3D11_RASTERIZER_DESC d = {}; if (s) s->GetDesc(&d); else { d.FillMode = D3D11_FILL_SOLID; d.CullMode = D3D11_CULL_BACK; d.DepthClipEnable = TRUE; } on = nullptr; if (!d.ScissorEnable) { d.ScissorEnable = TRUE; device->CreateRasterizerState(&d, &on); } if (s) s->AddRef(); bkCutRs[s] = on; }
    if (!on) { call(); if (s) s->Release(); return; }
    c->RSSetState(on); for (auto& q : v) { c->RSSetScissorRects(1, &q); call(); } c->RSSetState(s); if (s) s->Release();
}
// 그리기 하나를 빈(0) 바탕에 따로 그려 칸마다 (가장 낮은 알파, 가장 높은 알파, 색이 있는지)를 적는다. 셋 다 0 인 칸은 그 그리기를 빼도 화면이 같다.
template <class F> static void BkEach(ID3D11DeviceContext* c, int i, F call)
{
    bkBusy = true; const float zero[4] = {}; c->ClearRenderTargetView(bkIsoV, zero); c->OMSetRenderTargets(1, &bkIsoV, bkDsv); call(); c->OMSetRenderTargets(0, nullptr, nullptr); c->CopyResource(bkStage, bkIso);
    UINT tw = (bkW + 7) / 8, th = (bkH + 7) / 8; static std::vector<unsigned char> lo, hi, any; lo.assign(tw * th, 255); hi.assign(tw * th, 0); any.assign(tw * th, 0); UINT64 px = 0; D3D11_MAPPED_SUBRESOURCE m;
    if (SUCCEEDED(c->Map(bkStage, 0, D3D11_MAP_READ, 0, &m)))
    {
        for (UINT y = 0; y < bkH; y++)
        {
            auto row = reinterpret_cast<const UINT*>(static_cast<unsigned char*>(m.pData) + y * m.RowPitch); UINT t = (y >> 3) * tw;
            for (UINT x = 0; x < bkW; x += 8, t++)
            {
                UINT o = 0, e = x + 8 < bkW ? x + 8 : bkW; for (UINT q = x; q < e; q++) o |= row[q];
                if (!o) { lo[t] = 0; continue; }
                for (UINT q = x; q < e; q++) { UINT v = row[q]; auto a = static_cast<unsigned char>(v >> 24); if (a < lo[t]) lo[t] = a; if (a > hi[t]) hi[t] = a; if (v & 0xffffff) any[t] = 1; px += v != 0; }
            }
        }
        c->Unmap(bkStage, 0);
    }
    else bkBad++;
    UINT tiles = 0, full = 0; for (UINT t = 0; t < tw * th; t++) { tiles += hi[t] || any[t]; full += lo[t] == 255; }
    if (static_cast<int>(bkLo.size()) == i) { bkLo.push_back(lo); std::vector<unsigned char> u(tw * th); for (UINT t = 0; t < tw * th; t++) u[t] = hi[t] || any[t]; bkUse.push_back(std::move(u)); }
    if (bkEachFile) { fwrite(lo.data(), 1, lo.size(), bkEachFile); for (UINT t = 0; t < tw * th; t++) hi[t] = hi[t] || any[t] ? (hi[t] ? hi[t] : 1) : 0; fwrite(hi.data(), 1, hi.size(), bkEachFile); }
    if (bkEachTsv) fprintf(bkEachTsv, "%d\t%llu\t%u\t%u\n", i, px, tiles, full);
    c->OMSetRenderTargets(1, &bkRtv, bkDsv); bkBusy = false; call();
}
template <class F> static void BkDrawCall(ID3D11DeviceContext* c, int kind, UINT n, UINT inst, F call)
{
    if (!bkActive || bkBusy || !bkBound) { call(); return; }
    int i = bkIndex++;
    if (bkPhase == 1)
    {
        BkDraw d = {}; d.kind = kind; d.n = n; d.inst = inst; d.grabsBefore = bkGrabs;
        ID3D11BlendState* b = nullptr; float f[4]; UINT m; c->OMGetBlendState(&b, f, &m); if (b) { b->GetDesc(&d.bl); d.hasBl = true; b->Release(); }
        ID3D11DepthStencilState* s = nullptr; UINT ref; c->OMGetDepthStencilState(&s, &ref); if (s) { s->GetDesc(&d.ds); d.hasDs = true; s->Release(); }
        ID3D11PixelShader* p = nullptr; c->PSGetShader(&p, nullptr, nullptr); d.ps = p; if (p) p->Release();
        ID3D11ShaderResourceView* v = nullptr; c->PSGetShaderResources(0, 1, &v);
        if (v) { ID3D11Resource* r = nullptr; v->GetResource(&r); d.tex = r; ID3D11Texture2D* t = nullptr; if (SUCCEEDED(r->QueryInterface(&t))) { D3D11_TEXTURE2D_DESC td; t->GetDesc(&td); d.tw = td.Width; d.th = td.Height; d.tf = td.Format; t->Release(); } r->Release(); v->Release(); }
        D3D11_QUERY_DESC q = { D3D11_QUERY_PIPELINE_STATISTICS, 0 }; device->CreateQuery(&q, &d.q);
        c->Begin(d.q); call(); c->End(d.q); bkDraws.push_back(d); return;
    }
    if (bkPhase == 6) { BkEach(c, i, call); return; }
    if (bkPhase == 7) { BkCutDraw(c, i, call); return; }
    if (bkPhase >= 3 && i < bkStart[bkAt]) return;
    if (bkPhase == 5)
    {
        ID3D11DepthStencilState* s = nullptr; UINT ref; c->OMGetDepthStencilState(&s, &ref); c->OMSetDepthStencilState(BkCountState(s), 0); call(); c->OMSetDepthStencilState(s, ref); if (s) s->Release(); return;
    }
    call();
}
// 기하 조사: 그리기마다 정점·색인·상수 버퍼가 어디서 오는지(버퍼 종류, 간격, 위치)와 앞 그리기 뒤로 Map 을 몇 번 어떻게 불렀는지. 앞 60개 사각형은 내용도 적는다.
static FILE* bkGeom; static int bkGeomDumps; static std::string bkMaps; static int bkMapN;
static void BkGeomBytes(const char* tag, ID3D11Buffer* b, UINT at, UINT size)
{
    if (!b) return; D3D11_BUFFER_DESC d; b->GetDesc(&d); if (at >= d.ByteWidth) return; if (at + size > d.ByteWidth) size = d.ByteWidth - at;
    D3D11_BUFFER_DESC sd = {}; sd.ByteWidth = size; sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ; ID3D11Buffer* st = nullptr; if (FAILED(device->CreateBuffer(&sd, nullptr, &st))) return;
    D3D11_BOX box = { at, 0, 0, at + size, 1, 1 }; reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, UINT, UINT, UINT, ID3D11Resource*, UINT, const D3D11_BOX*)>(bkOrig[46])(context, st, 0, 0, 0, 0, b, 0, &box);
    D3D11_MAPPED_SUBRESOURCE m; if (SUCCEEDED(reinterpret_cast<HRESULT(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, D3D11_MAP, UINT, D3D11_MAPPED_SUBRESOURCE*)>(bkOrig[14])(context, st, 0, D3D11_MAP_READ, 0, &m)))
    { fprintf(bkGeom, "  %s", tag); for (UINT i = 0; i + 4 <= size; i += 4) { UINT v = *reinterpret_cast<UINT*>(static_cast<char*>(m.pData) + i); fprintf(bkGeom, " %08x", v); } fprintf(bkGeom, "\n"); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT)>(bkOrig[15])(context, st, 0); }
    st->Release();
}
static void BkGeometry(ID3D11DeviceContext* c, int i, int kind, UINT n, UINT start, INT base)
{
    if (!bkGeom) return; bkBusy = true;
    ID3D11Buffer *vb = nullptr, *ib = nullptr, *cb[4] = {}; UINT stride = 0, off = 0, ioff = 0; DXGI_FORMAT f = DXGI_FORMAT_UNKNOWN; c->IAGetVertexBuffers(0, 1, &vb, &stride, &off); c->IAGetIndexBuffer(&ib, &f, &ioff); c->VSGetConstantBuffers(0, 4, cb);
    D3D11_BUFFER_DESC vd = {}, id = {}; if (vb) vb->GetDesc(&vd); if (ib) ib->GetDesc(&id); ID3D11RasterizerState* rs = nullptr; c->RSGetState(&rs); D3D11_RASTERIZER_DESC rd = {}; if (rs) { rs->GetDesc(&rd); rs->Release(); }
    ID3D11VertexShader* vs = nullptr; c->VSGetShader(&vs, nullptr, nullptr); if (vs) vs->Release(); ID3D11InputLayout* il = nullptr; c->IAGetInputLayout(&il); if (il) il->Release(); D3D11_PRIMITIVE_TOPOLOGY topo; c->IAGetPrimitiveTopology(&topo);
    ID3D11ShaderResourceView* v = nullptr; c->PSGetShaderResources(0, 1, &v); UINT mips = 0; if (v) { D3D11_SHADER_RESOURCE_VIEW_DESC sd; v->GetDesc(&sd); mips = sd.Texture2D.MipLevels; v->Release(); } ID3D11SamplerState* sm = nullptr; c->PSGetSamplers(0, 1, &sm); D3D11_SAMPLER_DESC smd = {}; if (sm) { sm->GetDesc(&smd); sm->Release(); }
    fprintf(bkGeom, "%d\tkind %d n %u start %u base %d\tvb %p usage %d size %u stride %u off %u\tib %p usage %d size %u fmt %d off %u\tvs %p il %p topo %d scissor %d mips %u filter %x wrap %d %d\tmaps %d%s\n", i, kind, n, start, base, vb, vd.Usage, vd.ByteWidth, stride, off, ib, id.Usage, id.ByteWidth, f, ioff, vs, il, topo, rd.ScissorEnable, mips, smd.Filter, smd.AddressU, smd.AddressV, bkMapN, bkMaps.c_str());
    for (int k = 0; k < 4; k++) if (cb[k]) { D3D11_BUFFER_DESC d; cb[k]->GetDesc(&d); fprintf(bkGeom, "  cb%d %p usage %d size %u\n", k, cb[k], d.Usage, d.ByteWidth); }
    if (n == 6 && kind == 12 && bkGeomDumps < 60 && stride)
    {
        bkGeomDumps++; UINT is = f == DXGI_FORMAT_R16_UINT ? 2 : 4; BkGeomBytes("ib", ib, ioff + start * is, 6 * is); BkGeomBytes("vb", vb, off + static_cast<UINT>(base) * stride, 4 * stride);
        for (int k = 0; k < 4; k++) if (cb[k]) { char t[8]; sprintf_s(t, "c%d", k); BkGeomBytes(t, cb[k], 0, 1024); }
    }
    for (auto* q : cb) if (q) q->Release(); if (vb) vb->Release(); if (ib) ib->Release(); bkMaps.clear(); bkMapN = 0; bkBusy = false;
}
static HRESULT STDMETHODCALLTYPE BkMap(ID3D11DeviceContext* c, ID3D11Resource* r, UINT s, D3D11_MAP t, UINT f, D3D11_MAPPED_SUBRESOURCE* m)
{
    if (bkPhase == 1 && !bkBusy) { bkMapN++; if (bkMapN <= 12) { D3D11_RESOURCE_DIMENSION dim; r->GetType(&dim); UINT size = 0; if (dim == D3D11_RESOURCE_DIMENSION_BUFFER) { D3D11_BUFFER_DESC d; static_cast<ID3D11Buffer*>(r)->GetDesc(&d); size = d.ByteWidth; } char t2[80]; sprintf_s(t2, " map%d:%p/%u", t, r, size); bkMaps += t2; } }
    return reinterpret_cast<HRESULT(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, D3D11_MAP, UINT, D3D11_MAPPED_SUBRESOURCE*)>(bkOrig[14])(c, r, s, t, f, m);
}
static void STDMETHODCALLTYPE BkUpdate(ID3D11DeviceContext* c, ID3D11Resource* r, UINT s, const D3D11_BOX* b, const void* p, UINT rp, UINT dp)
{
    if (bkPhase == 1 && !bkBusy) { bkMapN++; if (bkMapN <= 12) { char t2[80]; sprintf_s(t2, " upd:%p", r); bkMaps += t2; } }
    reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, const D3D11_BOX*, const void*, UINT, UINT)>(bkOrig[48])(c, r, s, b, p, rp, dp);
}
static void STDMETHODCALLTYPE BkDrawIndexed(ID3D11DeviceContext* c, UINT n, UINT s, INT b) { if (bkPhase == 1 && bkActive && bkBound && !bkBusy) BkGeometry(c, bkIndex, 12, n, s, b); auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, INT)>(bkOrig[12]); BkDrawCall(c, 12, n, 1, [&] { f(c, n, s, b); }); }
static void STDMETHODCALLTYPE BkDrawPlain(ID3D11DeviceContext* c, UINT n, UINT s) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT)>(bkOrig[13]); BkDrawCall(c, 13, n, 1, [&] { f(c, n, s); }); }
static void STDMETHODCALLTYPE BkDrawIndexedInstanced(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, INT b, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, INT, UINT)>(bkOrig[20]); BkDrawCall(c, 20, n, i, [&] { f(c, n, i, s, b, si); }); }
static void STDMETHODCALLTYPE BkDrawInstanced(ID3D11DeviceContext* c, UINT n, UINT i, UINT s, UINT si) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT, UINT)>(bkOrig[21]); BkDrawCall(c, 21, n, i, [&] { f(c, n, i, s, si); }); }
static void STDMETHODCALLTYPE BkDrawIndexedIndirect(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT o) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Buffer*, UINT)>(bkOrig[39]); BkDrawCall(c, 39, 0, 0, [&] { f(c, b, o); }); }
static void STDMETHODCALLTYPE BkDrawIndirect(ID3D11DeviceContext* c, ID3D11Buffer* b, UINT o) { auto f = reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Buffer*, UINT)>(bkOrig[40]); BkDrawCall(c, 40, 0, 0, [&] { f(c, b, o); }); }
static void STDMETHODCALLTYPE BkTargets(ID3D11DeviceContext* c, UINT n, ID3D11RenderTargetView* const* r, ID3D11DepthStencilView* d)
{
    auto f = reinterpret_cast<PfRt>(bkOrig[33]);
    if (bkActive && !bkBusy)
    {
        bool ours = false; if (n >= 1 && r && r[0]) { ID3D11Resource* res = nullptr; r[0]->GetResource(&res); ours = res == bkCam; res->Release(); }
        bkBound = ours; if (ours) { f(c, 1, &bkRtv, bkDsv); return; } bkForeign++;
    }
    f(c, n, r, d);
}
static void BkGrab() { bkGrabs++; bkBusy = true; ID3D11RenderTargetView* r = nullptr; ID3D11DepthStencilView* d = nullptr; context->OMGetRenderTargets(1, &r, &d); context->OMSetRenderTargets(0, nullptr, nullptr); context->CopyResource(bkCam, bkRt); context->OMSetRenderTargets(1, &r, d); Drop(r); Drop(d); bkBusy = false; }
static void STDMETHODCALLTYPE BkCopyRegion(ID3D11DeviceContext* c, ID3D11Resource* d, UINT ds, UINT x, UINT y, UINT z, ID3D11Resource* s, UINT ss, const D3D11_BOX* b)
{ if (bkActive && !bkBusy && s == bkCam) BkGrab(); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, UINT, UINT, UINT, UINT, ID3D11Resource*, UINT, const D3D11_BOX*)>(bkOrig[46])(c, d, ds, x, y, z, s, ss, b); }
static void STDMETHODCALLTYPE BkCopy(ID3D11DeviceContext* c, ID3D11Resource* d, ID3D11Resource* s)
{ if (bkActive && !bkBusy && s == bkCam) BkGrab(); reinterpret_cast<void(STDMETHODCALLTYPE*)(ID3D11DeviceContext*, ID3D11Resource*, ID3D11Resource*)>(bkOrig[47])(c, d, s); }

static bool BkInit(ID3D11RenderTargetView* rtv, ID3D11DepthStencilView* dsv)
{
    ID3D11Resource* res = nullptr; rtv->GetResource(&res); ID3D11Texture2D* t = nullptr; res->QueryInterface(&t); D3D11_TEXTURE2D_DESC cd; t->GetDesc(&cd); t->Release();
    if (bkRt && bkCam == res && bkW == cd.Width && bkH == cd.Height) { res->Release(); return true; }
    Drop(bkIsoV); Drop(bkIso); Drop(bkRtv); Drop(bkRt); Drop(bkDsv); Drop(bkDs); Drop(bkStage); Drop(bkDsStage); bkCam = res; res->Release(); bkW = cd.Width; bkH = cd.Height;
    D3D11_RENDER_TARGET_VIEW_DESC rd; rtv->GetDesc(&rd); D3D11_DEPTH_STENCIL_VIEW_DESC dd; dsv->GetDesc(&dd);
    D3D11_TEXTURE2D_DESC d = {}; d.Width = bkW; d.Height = bkH; d.MipLevels = d.ArraySize = 1; d.SampleDesc.Count = 1; d.Format = cd.Format; d.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    rd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D; rd.Texture2D.MipSlice = 0;
    HRESULT h = device->CreateTexture2D(&d, nullptr, &bkRt); if (SUCCEEDED(h)) h |= device->CreateRenderTargetView(bkRt, &rd, &bkRtv);
    h |= device->CreateTexture2D(&d, nullptr, &bkIso); if (SUCCEEDED(h)) h |= device->CreateRenderTargetView(bkIso, &rd, &bkIsoV);
    bkDsFormat = dd.Format; d.Format = dd.Format == DXGI_FORMAT_D24_UNORM_S8_UINT ? DXGI_FORMAT_R24G8_TYPELESS : DXGI_FORMAT_R32G8X24_TYPELESS; d.BindFlags = D3D11_BIND_DEPTH_STENCIL;
    h |= device->CreateTexture2D(&d, nullptr, &bkDs); dd.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D; dd.Texture2D.MipSlice = 0; dd.Flags = 0; if (SUCCEEDED(h)) h |= device->CreateDepthStencilView(bkDs, &dd, &bkDsv);
    D3D11_TEXTURE2D_DESC s = d; s.BindFlags = 0; s.Usage = D3D11_USAGE_STAGING; s.CPUAccessFlags = D3D11_CPU_ACCESS_READ; h |= device->CreateTexture2D(&s, nullptr, &bkDsStage); s.Format = cd.Format; h |= device->CreateTexture2D(&s, nullptr, &bkStage);
    if (bkFile) fprintf(bkFile, "# %ux%u camera format %d depth %d init 0x%08lx\n", bkW, bkH, cd.Format, dd.Format, h);
    return SUCCEEDED(h) && (cd.Format == DXGI_FORMAT_R8G8B8A8_TYPELESS || cd.Format == DXGI_FORMAT_R8G8B8A8_UNORM || cd.Format == DXGI_FORMAT_B8G8R8A8_TYPELESS || cd.Format == DXGI_FORMAT_B8G8R8A8_UNORM || cd.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB);
}
static void BkFinish(const char* why) { if (bkEachFile) fclose(bkEachFile); if (bkEachTsv) fclose(bkEachTsv); bkEachFile = bkEachTsv = nullptr; if (bkFile) { fprintf(bkFile, "# end %s\n", why); fclose(bkFile); bkFile = nullptr; } bkPhase = 0; for (auto& d : bkDraws) Drop(d.q); InterlockedExchange(&bkDone, 1); }
static void BkBegin()
{
    if (bkPhase == 0) return;
    ID3D11RenderTargetView* rtv = nullptr; ID3D11DepthStencilView* dsv = nullptr; context->OMGetRenderTargets(1, &rtv, &dsv);
    if (!rtv || !dsv || !BkInit(rtv, dsv)) { Drop(rtv); Drop(dsv); BkFinish("init failed"); return; }
    Drop(bkCamR); Drop(bkCamD); bkCamR = rtv; bkCamD = dsv; ID3D11DeviceContext* c = context;
    c->OMSetRenderTargets(0, nullptr, nullptr);
    if (bkPhase <= 2 || bkPhase >= 5) c->CopyResource(bkRt, bkCam); else { const float v = bkPhase == 4 ? 1.0f : 0.0f; const float col[4] = { v, v, v, v }; c->ClearRenderTargetView(bkRtv, col); }
    c->ClearDepthStencilView(bkDsv, D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 0, 0); c->OMSetRenderTargets(1, &bkRtv, bkDsv);
    if (bkPhase == 7) { if (!bkTs0) { D3D11_QUERY_DESC q = { D3D11_QUERY_TIMESTAMP, 0 }; device->CreateQuery(&q, &bkTs0); device->CreateQuery(&q, &bkTs1); q.Query = D3D11_QUERY_TIMESTAMP_DISJOINT; device->CreateQuery(&q, &bkTsD); } c->Begin(bkTsD); c->End(bkTs0); }
    bkIndex = bkGrabs = 0; bkBound = true; bkBusy = false; if (bkPhase == 1) bkDraws.clear();
    void*** object = reinterpret_cast<void***>(context); bkOrig = *object; memcpy(bkMine, bkOrig, sizeof(bkMine));
    bkMine[12] = reinterpret_cast<void*>(&BkDrawIndexed); bkMine[13] = reinterpret_cast<void*>(&BkDrawPlain); bkMine[20] = reinterpret_cast<void*>(&BkDrawIndexedInstanced); bkMine[21] = reinterpret_cast<void*>(&BkDrawInstanced);
    bkMine[39] = reinterpret_cast<void*>(&BkDrawIndexedIndirect); bkMine[40] = reinterpret_cast<void*>(&BkDrawIndirect); bkMine[33] = reinterpret_cast<void*>(&BkTargets); bkMine[46] = reinterpret_cast<void*>(&BkCopyRegion); bkMine[47] = reinterpret_cast<void*>(&BkCopy);
    if (bkPhase == 1) { char f[640]; sprintf_s(f, "%s/geom.tsv", bkDir); if (bkGeom) fclose(bkGeom); bkGeom = nullptr; fopen_s(&bkGeom, f, "w"); bkGeomDumps = bkMapN = 0; bkMaps.clear(); bkMine[14] = reinterpret_cast<void*>(&BkMap); bkMine[48] = reinterpret_cast<void*>(&BkUpdate); }
    else if (bkGeom) { fclose(bkGeom); bkGeom = nullptr; }
    *object = bkMine; bkActive = true;
}
static void BkRead(std::vector<unsigned char>& out)
{
    context->CopyResource(bkStage, bkRt); D3D11_MAPPED_SUBRESOURCE m; out.assign(static_cast<size_t>(bkW) * bkH * 4, 0); if (FAILED(context->Map(bkStage, 0, D3D11_MAP_READ, 0, &m))) { bkBad++; return; }
    for (UINT y = 0; y < bkH; y++) memcpy(&out[static_cast<size_t>(y) * bkW * 4], static_cast<unsigned char*>(m.pData) + y * m.RowPitch, bkW * 4); context->Unmap(bkStage, 0);
}
static void BkDump(const char* name, const void* p, size_t n) { char f[640]; sprintf_s(f, "%s/%s", bkDir, name); FILE* o = nullptr; fopen_s(&o, f, "wb"); if (o) { fwrite(p, 1, n, o); fclose(o); } else bkBad++; }
static void BkEachOpen() { char f[640]; sprintf_s(f, "%s/each.u8", bkDir); fopen_s(&bkEachFile, f, "wb"); sprintf_s(f, "%s/each.tsv", bkDir); fopen_s(&bkEachTsv, f, "w"); if (bkEachTsv) fprintf(bkEachTsv, "draw\tpx\ttiles\tfull\n"); }
static void BkEnd()
{
    if (!bkActive) return;
    bool lost = *reinterpret_cast<void***>(context) != bkMine; if (!lost) *reinterpret_cast<void***>(context) = bkOrig; bkActive = false; ID3D11DeviceContext* c = context;
    c->OMSetRenderTargets(0, nullptr, nullptr); UINT tw = (bkW + 7) / 8, th = (bkH + 7) / 8; char name[64];
    if (lost && bkFile) fprintf(bkFile, "# vtable lost phase %d\n", bkPhase);
    if (bkPhase == 1)
    {
        UINT64 total = 0; for (auto& d : bkDraws) { D3D11_QUERY_DATA_PIPELINE_STATISTICS s; while (c->GetData(d.q, &s, sizeof(s), 0) == S_FALSE) Sleep(0); d.psInv = s.PSInvocations; d.prims = s.CPrimitives; total += d.psInv; }
        fprintf(bkFile, "draw\tkind\tn\tinst\tpsinv\tprims\tsrc\tdst\top\tsrcA\tdstA\tmask\tstencil\tzwrite\tzfunc\tps\ttex\ttw\tth\ttf\tgrabs\n"); int i = 0;
        for (auto& d : bkDraws) { auto& r = d.bl.RenderTarget[0]; bool on = d.hasBl && r.BlendEnable; fprintf(bkFile, "%d\t%d\t%u\t%u\t%llu\t%llu\t%d\t%d\t%d\t%d\t%d\t%d\t%d\t%d\t%d\t%p\t%p\t%u\t%u\t%d\t%d\n", i++, d.kind, d.n, d.inst, d.psInv, d.prims, on ? r.SrcBlend : 2, on ? r.DestBlend : 1, on ? r.BlendOp : 1, on ? r.SrcBlendAlpha : 2, on ? r.DestBlendAlpha : 1, d.hasBl ? r.RenderTargetWriteMask : 15, d.hasDs && d.ds.StencilEnable, !d.hasDs || (d.ds.DepthEnable && d.ds.DepthWriteMask), d.hasDs ? (d.ds.DepthEnable ? d.ds.DepthFunc : 0) : 2, d.ps, d.tex, d.tw, d.th, d.tf, d.grabsBefore); }
        bkStart.clear(); UINT64 sum = 0; int k = 0; if (bkSteps > 0) for (size_t j = 0; j < bkDraws.size(); j++) { if (sum >= total * k / bkSteps) { bkStart.push_back(static_cast<int>(j)); while (k < bkSteps && sum >= total * k / bkSteps) k++; if (k >= bkSteps) break; } sum += bkDraws[j].psInv; }
        fprintf(bkFile, "# draws %zu psinv %llu screens %.3f steps %zu\n", bkDraws.size(), total, total / static_cast<double>(bkW * static_cast<double>(bkH)), bkStart.size()); bkPhase = 2; bkAt = 0;
    }
    else if (bkPhase == 2) { if (bkIndex != static_cast<int>(bkDraws.size())) bkCountDiff++; BkRead(bkBase); BkDump("base.rgba", bkBase.data(), bkBase.size()); bkPhase = bkSteps > 0 ? 3 : 6; if (bkPhase == 6) BkEachOpen(); }
    else if (bkPhase == 6) { if (bkIndex != static_cast<int>(bkDraws.size())) bkCountDiff++; BkCutPlan(); bkAt = 0; bkPhase = 7; }
    else if (bkPhase == 7)
    {
        c->End(bkTs1); c->End(bkTsD); D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj; UINT64 a = 0, z = 0; while (c->GetData(bkTsD, &dj, sizeof(dj), 0) == S_FALSE) Sleep(0); c->GetData(bkTs0, &a, 8, 0); c->GetData(bkTs1, &z, 8, 0);
        int k = bkAt % bkCutN, q = bkAt / bkCutN; bkCutUs[k][q] = dj.Disjoint ? -1 : (z - a) * 1e6 / dj.Frequency; if (bkIndex != static_cast<int>(bkDraws.size())) bkCountDiff++;
        if (q == 0) { std::vector<unsigned char> now; BkRead(now); bkCutDiff[k] = 0; bkCutMax[k] = 0; for (size_t p = 0; p + 3 < now.size(); p += 4) { int mx = 0; for (int w = 0; w < 3; w++) mx = std::max<int>(mx, std::abs(now[p + w] - bkBase[p + w])); if (mx) bkCutDiff[k]++; bkCutMax[k] = std::max<int>(bkCutMax[k], mx); } }
        if (++bkAt < bkCutN * bkCutRounds) goto shown;
        for (k = 0; k < bkCutN; k++) { double v[bkCutRounds]; int n = 0; for (int w = 2; w < bkCutRounds; w++) if (bkCutUs[k][w] > 0) v[n++] = bkCutUs[k][w]; std::sort(v, v + n); fprintf(bkFile, "cut\t%d\tmerge\t%d\thide\t%d\tgpu_us\t%.0f\tlow\t%.0f\tdiff_px\t%llu\tmax\t%d\n", k, bkCuts[k].merge, bkCuts[k].hide, n ? v[n / 2] : 0, n ? v[0] : 0, bkCutDiff[k], bkCutMax[k]); }
        fprintf(bkFile, "# read errors %d draw count changes %d foreign targets %d\n", bkBad, bkCountDiff, bkForeign); BkFinish("ok"); }
    else if (bkPhase == 3) { if (bkIndex != static_cast<int>(bkDraws.size())) bkCountDiff++; BkRead(bkBlack); bkPhase = 4; }
    else if (bkPhase == 4)
    {
        if (bkIndex != static_cast<int>(bkDraws.size())) bkCountDiff++;
        std::vector<unsigned char> white; BkRead(white); std::vector<unsigned char> tile(tw * th, 0), alpha(tw * th, 0); UINT64 same = 0, wrong = 0, order = 0;
        for (UINT y = 0; y < bkH; y++) for (UINT x = 0; x < bkW; x++)
        {
            size_t p = (static_cast<size_t>(y) * bkW + x) * 4; int mx = 0; for (int q = 0; q < 3; q++) { int d = white[p + q] - bkBlack[p + q]; if (d < 0) order++; mx = std::max<int>(mx, d < 0 ? -d : d); }
            auto& t = tile[(y >> 3) * tw + (x >> 3)]; t = static_cast<unsigned char>(std::max<int>(t, mx)); int da = std::abs(white[p + 3] - bkBlack[p + 3]); auto& a = alpha[(y >> 3) * tw + (x >> 3)]; a = static_cast<unsigned char>(std::max<int>(a, da));
            if (mx == 0) { same++; if (memcmp(&bkBlack[p], &bkBase[p], 3) != 0) wrong++; }
        }
        sprintf_s(name, "diff-%02d.u8", bkAt); BkDump(name, tile.data(), tile.size()); sprintf_s(name, "alpha-%02d.u8", bkAt); BkDump(name, alpha.data(), alpha.size());
        fprintf(bkFile, "step\t%d\tstart\t%d\tproved_px\t%.5f\twrong\t%llu\twhite_below_black\t%llu\n", bkAt, bkStart[bkAt], same / static_cast<double>(bkW * static_cast<double>(bkH)), wrong, order); bkPhase = 5;
    }
    else if (bkPhase == 5)
    {
        c->CopyResource(bkDsStage, bkDs); D3D11_MAPPED_SUBRESOURCE m; std::vector<UINT> n(tw * th, 0);
        if (SUCCEEDED(c->Map(bkDsStage, 0, D3D11_MAP_READ, 0, &m))) { bool d24 = bkDsFormat == DXGI_FORMAT_D24_UNORM_S8_UINT; for (UINT y = 0; y < bkH; y++) { auto row = static_cast<unsigned char*>(m.pData) + y * m.RowPitch; for (UINT x = 0; x < bkW; x++) n[(y >> 3) * tw + (x >> 3)] += d24 ? row[x * 4 + 3] : row[x * 8 + 4]; } c->Unmap(bkDsStage, 0); } else bkBad++;
        sprintf_s(name, "count-%02d.u32", bkAt); BkDump(name, n.data(), n.size() * 4); bkAt++; bkPhase = 3;
        if (bkAt >= static_cast<int>(bkStart.size())) { fprintf(bkFile, "# read errors %d draw count changes %d foreign targets %d\n", bkBad, bkCountDiff, bkForeign); BkFinish("ok"); }
    }
shown:
    c->CopyResource(bkCam, bkRt); if (!bkBase.empty()) c->UpdateSubresource(bkCam, 0, nullptr, bkBase.data(), bkW * 4, 0);   // 화면에는 원본을 보인다
    if (bkBound) c->OMSetRenderTargets(1, &bkCamR, bkCamD);
}
extern "C" __declspec(dllexport) int __stdcall bracket_run(const char* dir, int steps)
{
    if (!InterlockedCompareExchange(&bkDone, 0, 0)) return 0; strcpy_s(bkDir, dir); bkSteps = steps; char f[640]; sprintf_s(f, "%s/draws.tsv", dir); fopen_s(&bkFile, f, "w"); if (!bkFile) return -1;
    bkBad = bkCountDiff = bkForeign = 0; bkBase.clear(); bkLo.clear(); bkUse.clear(); InterlockedExchange(&bkDone, 0); bkPhase = 1; return 1;
}
extern "C" __declspec(dllexport) int __stdcall bracket_done() { return bkDone; }
