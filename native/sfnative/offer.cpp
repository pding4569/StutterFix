// StutterFix: DXGI OfferResources / ReclaimResources / QueryVideoMemoryInfo on Unity's render thread.
// Microsoft: most DXGI calls must not run while another thread uses the immediate context
// (calling them from Unity's main thread crashed inside the NVIDIA driver). The managed side issues this
// as a plugin event, so it executes in order with the draw calls on the thread that owns the context.
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_4.h>

void CutAbsent(ID3D11Resource* resource, bool gone);   // cutdraw.cpp: no alpha table may be built from an image whose content is away
static void Tell(IUnknown* any, bool gone)
{
    ID3D11Resource* r = nullptr;
    if (any && SUCCEEDED(any->QueryInterface(__uuidof(ID3D11Resource), reinterpret_cast<void**>(&r)))) { CutAbsent(r, gone); r->Release(); }
}

struct SfOfferJob
{
    int op;                     // 1 offer, 2 reclaim, 3 video memory budget, 4 upload pixels into an existing texture
    int count;
    int priority;               // DXGI_OFFER_RESOURCE_PRIORITY
    long hr;
    volatile long done;
    int pad;
    IDXGIResource** resources;  // owned references held by the managed side until the job is done
    BOOL* discarded;
    unsigned long long usage;   // op 4: address of the RGBA pixels
    unsigned long long budget;  // op 4: width | height << 32
};

// Refills a discarded image in place. UpdateSubresource copies the pixels before returning and touches no pipeline state.
static HRESULT Upload(SfOfferJob* job)
{
    if (job->count != 1 || !job->resources || !job->resources[0] || !job->usage) return E_INVALIDARG;
    ID3D11Texture2D* texture = nullptr;
    HRESULT hr = reinterpret_cast<IUnknown*>(job->resources[0])->QueryInterface(__uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&texture));
    if (FAILED(hr)) return hr;
    const UINT width = static_cast<UINT>(job->budget & 0xFFFFFFFFu), height = static_cast<UINT>(job->budget >> 32);
    D3D11_TEXTURE2D_DESC desc = {};
    texture->GetDesc(&desc);
    if (desc.Width != width || desc.Height != height || desc.MipLevels != 1 || desc.ArraySize != 1 || desc.SampleDesc.Count != 1
        || desc.Usage != D3D11_USAGE_DEFAULT || desc.Format < DXGI_FORMAT_R8G8B8A8_TYPELESS || desc.Format > DXGI_FORMAT_R8G8B8A8_UNORM_SRGB)
        hr = DXGI_ERROR_INVALID_CALL;
    else
    {
        ID3D11Device* device = nullptr;
        ID3D11DeviceContext* context = nullptr;
        texture->GetDevice(&device);
        device->GetImmediateContext(&context);
        context->UpdateSubresource(texture, 0, nullptr, reinterpret_cast<const void*>(job->usage), width * 4, 0);
        hr = device->GetDeviceRemovedReason();
        if (SUCCEEDED(hr)) Tell(texture, false);
        context->Release();
        device->Release();
    }
    texture->Release();
    return hr;
}

static HRESULT Budget(IDXGIDevice2* device, SfOfferJob* job)
{
    IDXGIAdapter* adapter = nullptr;
    HRESULT hr = device->GetAdapter(&adapter);
    if (FAILED(hr)) return hr;
    IDXGIAdapter3* adapter3 = nullptr;
    hr = adapter->QueryInterface(__uuidof(IDXGIAdapter3), reinterpret_cast<void**>(&adapter3));
    adapter->Release();
    if (FAILED(hr)) return hr;
    DXGI_QUERY_VIDEO_MEMORY_INFO info = {};
    hr = adapter3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &info);
    adapter3->Release();
    job->usage = info.CurrentUsage;
    job->budget = info.Budget;
    return hr;
}

static void __stdcall OfferEvent(int, void* data)
{
    SfOfferJob* job = static_cast<SfOfferJob*>(data);
    if (!job) return;
    HRESULT hr = E_INVALIDARG;
    if (job->op == 4) hr = Upload(job);
    else if (job->count > 0 && job->resources && job->resources[0])
    {
        IDXGIDevice2* device = nullptr;
        ID3D11Device* d3d = nullptr;
        hr = job->resources[0]->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&d3d));
        if (SUCCEEDED(hr))
        {
            hr = d3d->QueryInterface(__uuidof(IDXGIDevice2), reinterpret_cast<void**>(&device));
            d3d->Release();
        }
        if (SUCCEEDED(hr))
        {
            if (job->op == 1)
            {
                for (int i = 0; i < job->count; i++) Tell(job->resources[i], true);
                hr = device->OfferResources(static_cast<UINT>(job->count), job->resources, static_cast<DXGI_OFFER_RESOURCE_PRIORITY>(job->priority));
                if (FAILED(hr)) for (int i = 0; i < job->count; i++) Tell(job->resources[i], false);
            }
            else if (job->op == 2)
            {
                hr = device->ReclaimResources(static_cast<UINT>(job->count), job->resources, job->discarded);
                // Discarded images stay marked until their pixels are uploaded again.
                if (SUCCEEDED(hr) && job->discarded) for (int i = 0; i < job->count; i++) if (!job->discarded[i]) Tell(job->resources[i], false);
            }
            else
                hr = Budget(device, job);
            device->Release();
        }
    }
    job->hr = hr;
    InterlockedExchange(&job->done, 1);
}

extern "C" void* __stdcall sf_offer_event()
{
    return reinterpret_cast<void*>(&OfferEvent);
}
