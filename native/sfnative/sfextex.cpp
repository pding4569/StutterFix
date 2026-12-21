// 외부 텍스처(2026-12-21): 미리 푼 그림을 유니티 CPU 쪽 텍스처 메모리를 거치지 않고 D3D11 텍스처로 바로 만든다.
// 유니티가 새로 잡은 텍스처 메모리에 처음 쓸 때의 페이지 폴트(HELLO 넣기 0.8초, DD 1.4초)를 없앤다.
// 유니티는 Texture2D.CreateExternalTexture 로 이 텍스처를 쓴다(소유하지 않음: 해제는 sf_ext_release). StutterFix 자체 구현.
#include <d3d11.h>
#include <stdint.h>

static ID3D11Device* g_dev = nullptr;

// res: 유니티 텍스처의 GetNativeTexturePtr (ID3D11Resource). 장치를 얻고 그 텍스처의 설명을 out[0..5] 에 쓴다:
// 형식, 쓰임새, 묶기, CPU 접근, 기타, 밉 수. 돌려주는 값: 장치 생성 플래그(실패 -1)
extern "C" __declspec(dllexport) int sf_ext_probe(void* res, int* out)
{
    if (!res || !out) return -1;
    ID3D11Resource* r = static_cast<ID3D11Resource*>(res);
    ID3D11Texture2D* t = nullptr;
    if (FAILED(r->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&t))) || !t) return -1;
    D3D11_TEXTURE2D_DESC d; t->GetDesc(&d);
    out[0] = (int)d.Format; out[1] = (int)d.Usage; out[2] = (int)d.BindFlags; out[3] = (int)d.CPUAccessFlags; out[4] = (int)d.MiscFlags; out[5] = (int)d.MipLevels;
    if (!g_dev) t->GetDevice(&g_dev);
    t->Release();
    return g_dev ? (int)g_dev->GetCreationFlags() : -1;
}

// 한 장(밉 1개) 만들기. data 는 유니티 LoadRawTextureData 에 넘길 바이트 그대로, pitch = 한 줄(블록 줄) 바이트. 실패하면 nullptr
extern "C" __declspec(dllexport) void* sf_ext_create(int w, int h, int format, int bind, int misc, const void* data, int pitch)
{
    if (!g_dev || w <= 0 || h <= 0 || !data || pitch <= 0) return nullptr;
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = (UINT)w; d.Height = (UINT)h; d.MipLevels = 1; d.ArraySize = 1; d.Format = (DXGI_FORMAT)format;
    d.SampleDesc.Count = 1; d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = (UINT)bind; d.MiscFlags = (UINT)misc;
    D3D11_SUBRESOURCE_DATA s = {}; s.pSysMem = data; s.SysMemPitch = (UINT)pitch;
    ID3D11Texture2D* t = nullptr;
    if (FAILED(g_dev->CreateTexture2D(&d, &s, &t))) return nullptr;
    return t;
}

extern "C" __declspec(dllexport) void sf_ext_release(void* t)
{
    if (t) static_cast<IUnknown*>(t)->Release();
}

// 참조 수 보기(시험용): AddRef 뒤 Release 가 돌려주는 값
extern "C" __declspec(dllexport) int sf_ext_refs(void* t)
{
    if (!t) return -1;
    IUnknown* u = static_cast<IUnknown*>(t);
    u->AddRef();
    return (int)u->Release();
}

// 렌더 스레드에서 놓기: 메인 스레드가 묶음 번호를 붙여 넣고(sf_ext_queue), 같은 번호의 플러그인 이벤트가 렌더 스레드에서
// 그 번호 이하를 놓는다. 유니티가 지운 텍스처의 렌더 스레드 삭제 명령(그 프레임 끝에 들어감) 뒤에 이벤트가 실행되도록,
// 메인 스레드는 지운 다음 프레임부터만 넣는다.
#include <vector>
#include <mutex>
struct ExtPending { int batch; IUnknown* tex; };
static std::mutex g_qlock;
static std::vector<ExtPending> g_queue;
static volatile long g_releasedOnRender = 0, g_zeroOnRender = 0;

extern "C" __declspec(dllexport) void sf_ext_queue(void* t, int batch)
{
    if (!t) return;
    std::lock_guard<std::mutex> g(g_qlock);
    g_queue.push_back({ batch, static_cast<IUnknown*>(t) });
}

static void __stdcall ext_release_event(int batch)
{
    std::vector<IUnknown*> todo;
    {
        std::lock_guard<std::mutex> g(g_qlock);
        size_t k = 0;
        for (size_t i = 0; i < g_queue.size(); i++)
        {
            if (g_queue[i].batch <= batch) todo.push_back(g_queue[i].tex);
            else g_queue[k++] = g_queue[i];
        }
        g_queue.resize(k);
    }
    for (IUnknown* u : todo) { if (u->Release() == 0) InterlockedIncrement(&g_zeroOnRender); InterlockedIncrement(&g_releasedOnRender); }
}

extern "C" __declspec(dllexport) void* sf_ext_release_func() { return reinterpret_cast<void*>(&ext_release_event); }
extern "C" __declspec(dllexport) int sf_ext_released_count() { return (int)g_releasedOnRender; }

// 놓았을 때 참조가 0 이 된 수(유니티가 참조를 잡지 않았다는 뜻: 0 이어야 한다)
extern "C" __declspec(dllexport) int sf_ext_zero_count() { return (int)g_zeroOnRender; }
