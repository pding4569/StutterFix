// 화면 읽기(GrabPass)의 복사를 필요한 자리만 (2026-12-27)
//
// 혼합 모드 장식은 그리기 전에 화면을 읽는다. 엔진은 그때마다 화면 전체를 다른 그림으로 복사한다(GfxDeviceD3D11Base::GrabIntoRenderTexture -> CopySubresourceRegion, 2560x1600 이면 16MB).
// 그 장식의 셰이더는 자기 픽셀과 같은 자리의 화면만 읽으므로 장식이 덮는 자리만 있으면 된다.
// 이 함수는 렌더 스레드만 지나간다. 고치는 일도 렌더 스레드에서(플러그인 사건으로) 하므로 실행 중인 코드와 겹치지 않는다. 한 번 고치면 되돌리지 않고, 끄면 원래 호출을 그대로 넘긴다.
#include <windows.h>
#include <d3d11.h>
#include <cstdint>
#include <cstring>
#include "nearpage.h"

namespace
{
typedef unsigned long long u64;
constexpr unsigned Function = 0x92BCE0, Call = 0x92C0E1; const unsigned char CallBytes[6] = { 0xFF, 0x90, 0x70, 0x01, 0, 0 };
const struct { unsigned rva, size; u64 hash; } CODE[] = { { Function, 0x71C, 0 } };
enum { COPIES, PIXELS, SKIPPED, COUNT };
unsigned char* engine; unsigned char* stub; volatile long mode, state; long long total[COUNT]; u64 seen;

void STDMETHODCALLTYPE Copy(ID3D11DeviceContext* c, ID3D11Resource* to, UINT toSub, UINT x, UINT y, UINT z, ID3D11Resource* from, UINT fromSub, const D3D11_BOX* box)
{
    const long m = mode;
    if (m) { total[COPIES]++; if (box) total[PIXELS] += static_cast<long long>(box->right - box->left) * (box->bottom - box->top); }
    if (m == 2) { total[SKIPPED]++; return; }   // 상한 시험: 그림이 틀린다
    c->CopySubresourceRegion(to, toSub, x, y, z, from, fromSub, box);
}

int Install()
{
    if (memcmp(engine + Call, CallBytes, 6)) return -11;
    u64 h = 0xCBF29CE484222325ull; for (unsigned k = 0; k < CODE[0].size; k++) h = (h ^ engine[Function + k]) * 0x100000001B3ull; seen = h;
    if (CODE[0].hash && h != CODE[0].hash) return -1;
    stub = NearPage(reinterpret_cast<uint64_t>(engine + Call)); if (!stub) return -6;
    memset(stub, 0xCC, 4096); const unsigned char jump[6] = { 0xFF, 0x25, 0, 0, 0, 0 }; const auto to = &Copy; memcpy(stub, jump, 6); memcpy(stub + 6, &to, 8);
    DWORD old; if (!VirtualProtect(stub, 4096, PAGE_EXECUTE_READ, &old)) return -7;
    FlushInstructionCache(GetCurrentProcess(), stub, 4096);
    const long long gap = stub - (engine + Call + 5); if (gap > INT32_MAX || gap < INT32_MIN) return -8;
    unsigned char b[6] = { 0xE8, 0, 0, 0, 0, 0x90 }; const int d = static_cast<int>(gap); memcpy(b + 1, &d, 4);
    if (!VirtualProtect(engine + Call, 6, PAGE_EXECUTE_READWRITE, &old)) return -9;
    memcpy(engine + Call, b, 6); VirtualProtect(engine + Call, 6, old, &old); FlushInstructionCache(GetCurrentProcess(), engine + Call, 6); return 1;
}
void __stdcall Event(int) { if (state == 0 && engine) state = Install(); }   // 렌더 스레드에서 불린다
}

extern "C" void* __stdcall sf_grab_event(char* module) { engine = reinterpret_cast<unsigned char*>(module); return reinterpret_cast<void*>(&Event); }
extern "C" int __stdcall sf_grab_mode(int m) { mode = m; return state; }   // 0 그대로, 1 세기, 2 안 함(상한 시험). 돌려주는 값: 0 아직, 1 연결됨, 음수 안 함
extern "C" void __stdcall sf_grab_status(long long* out, int clear) { for (int i = 0; i < COUNT; i++) { out[i] = total[i]; if (clear) total[i] = 0; } out[COUNT] = static_cast<long long>(seen); }
