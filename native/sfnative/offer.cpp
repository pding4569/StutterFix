// StutterFix: DXGI OfferResources / ReclaimResources / QueryVideoMemoryInfo on Unity's render thread.
// Microsoft: most DXGI calls must not run while another thread uses the immediate context
// (calling them from Unity's main thread crashed inside the NVIDIA driver). The managed side issues this
// as a plugin event, so it executes in order with the draw calls on the thread that owns the context.
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_4.h>

struct SfOfferJob
{
    int op;                     // 1 offer, 2 reclaim, 3 video memory budget
    int count;
    int priority;               // DXGI_OFFER_RESOURCE_PRIORITY
    long hr;
    volatile long done;
    int pad;
    IDXGIResource** resources;  // owned references held by the managed side until the job is done
    BOOL* discarded;
    unsigned long long usage;
    unsigned long long budget;
};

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
    if (job->count > 0 && job->resources && job->resources[0])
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
                hr = device->OfferResources(static_cast<UINT>(job->count), job->resources, static_cast<DXGI_OFFER_RESOURCE_PRIORITY>(job->priority));
            else if (job->op == 2)
                hr = device->ReclaimResources(static_cast<UINT>(job->count), job->resources, job->discarded);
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
