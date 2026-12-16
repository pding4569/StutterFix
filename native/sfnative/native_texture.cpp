#include <d3d11.h>
#include <wrl/client.h>
#include <atomic>
#include <cstdint>
#include <new>

using Microsoft::WRL::ComPtr;

namespace {
struct Format {
    DXGI_FORMAT typeless, unorm, srgb;
    UINT blockWidth, blockBytes;
};

// Indices shared with NativeTexCreate.cs.
constexpr Format formats[] = {
    {DXGI_FORMAT_R8G8B8A8_TYPELESS, DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT_R8G8B8A8_UNORM_SRGB, 1, 4},
    {DXGI_FORMAT_BC1_TYPELESS, DXGI_FORMAT_BC1_UNORM, DXGI_FORMAT_BC1_UNORM_SRGB, 4, 8},
    {DXGI_FORMAT_BC3_TYPELESS, DXGI_FORMAT_BC3_UNORM, DXGI_FORMAT_BC3_UNORM_SRGB, 4, 16},
    {DXGI_FORMAT_BC7_TYPELESS, DXGI_FORMAT_BC7_UNORM, DXGI_FORMAT_BC7_UNORM_SRGB, 4, 16}
};

bool validIndex(int index) { return index >= 0 && index < 4; }
bool matches(const Format& format, DXGI_FORMAT dxgi) {
    return dxgi == format.typeless || dxgi == format.unorm || dxgi == format.srgb;
}

// D3D11 releases this private-data reference when the resource dies. Holding
// the marker does not keep the resource alive or perturb its COM count.
class ResourceWatch final : public IUnknown {
    std::atomic<ULONG> refs{1};
public:
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (iid != __uuidof(IUnknown)) return E_NOINTERFACE;
        *result = static_cast<IUnknown*>(this);
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override {
        const auto remaining = --refs;
        if (!remaining) delete this;
        return remaining;
    }
};

constexpr GUID watchKey{0xe0da94dd, 0x93b7, 0x48d0, {0xa4, 0x37, 0x91, 0x50, 0x1a, 0x3d, 0x9b, 0x7c}};
std::atomic<ULONG> watchId{0};
}

extern "C" ID3D11Device* sf_nt_device(ID3D11Resource* resource) {
    if (!resource) return nullptr;
    ComPtr<ID3D11Device> device;
    resource->GetDevice(&device);
    if (!device || (device->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED)) return nullptr;
    return device.Detach();
}

extern "C" int sf_nt_format(ID3D11Resource* resource, ID3D11Device* device, int index) {
    if (!resource || !device || !validIndex(index)) return DXGI_FORMAT_UNKNOWN;
    ComPtr<ID3D11Device> owner;
    resource->GetDevice(&owner);
    if (owner.Get() != device) return DXGI_FORMAT_UNKNOWN;
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(resource->QueryInterface(IID_PPV_ARGS(&texture)))) return DXGI_FORMAT_UNKNOWN;
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    if (desc.ArraySize != 1 || desc.MipLevels != 1 || desc.SampleDesc.Count != 1 ||
        !(desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) || !matches(formats[index], desc.Format)) return DXGI_FORMAT_UNKNOWN;
    return desc.Format;
}

extern "C" ID3D11ShaderResourceView* sf_nt_create(ID3D11Device* device, int index, int resourceFormat,
    int srgb, int width, int height, const void* data, std::int64_t bytes) {
    if (!device || !data || !validIndex(index) || width <= 0 || height <= 0 ||
        width > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION || height > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION)
        return nullptr;
    const auto& format = formats[index];
    const auto dxgi = static_cast<DXGI_FORMAT>(resourceFormat);
    if (!matches(format, dxgi)) return nullptr;
    const auto w = static_cast<UINT>(width), h = static_cast<UINT>(height);
    if (w % format.blockWidth || h % format.blockWidth) return nullptr;
    const UINT pitch = w / format.blockWidth * format.blockBytes;
    if (bytes != static_cast<std::int64_t>(pitch) * (h / format.blockWidth)) return nullptr;

    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = dxgi;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA initial{ data, pitch, 0 };
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(device->CreateTexture2D(&desc, &initial, &texture))) return nullptr;

    D3D11_SHADER_RESOURCE_VIEW_DESC viewDesc{};
    viewDesc.Format = dxgi == format.typeless ? (srgb ? format.srgb : format.unorm) : dxgi;
    viewDesc.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    viewDesc.Texture2D.MipLevels = 1;
    ComPtr<ID3D11ShaderResourceView> view;
    if (FAILED(device->CreateShaderResourceView(texture.Get(), &viewDesc, &view))) return nullptr;
    return view.Detach();
}

// The caller holds the view reference throughout this diagnostic.
extern "C" UINT sf_nt_refs(ID3D11ShaderResourceView* view, UINT* resourceRefs) {
    ID3D11Resource* resource = nullptr;
    view->GetResource(&resource);
    *resourceRefs = resource->Release();
    view->AddRef();
    return view->Release();
}

extern "C" int sf_nt_bound(ID3D11ShaderResourceView* view, ID3D11Resource* resource) {
    if (!view || !resource) return 0;
    ComPtr<ID3D11Resource> target;
    view->GetResource(&target);
    if (target.Get() == resource) return 1;
    ComPtr<IUnknown> a, b;
    return SUCCEEDED(target.As(&a)) && SUCCEEDED(resource->QueryInterface(IID_PPV_ARGS(&b))) && a.Get() == b.Get();
}

extern "C" IUnknown* sf_nt_watch(ID3D11Resource* resource) {
    if (!resource) return nullptr;
    ComPtr<IUnknown> watch;
    watch.Attach(new (std::nothrow) ResourceWatch);
    GUID key = watchKey;
    key.Data1 ^= ++watchId;
    if (!watch || FAILED(resource->SetPrivateDataInterface(key, watch.Get()))) return nullptr;
    return watch.Detach();
}
