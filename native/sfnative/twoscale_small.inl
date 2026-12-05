// 원본 포인터는 약한 키다. 살아 있는 SRV에서만 PrivateData를 읽으며 캐시는
// 원본 SRV/리소스를 AddRef하지 않는다. low draw 중의 임시 참조만 즉시 되돌려 놓는다.
static const GUID smallViewTag={0x79068e23,0xdd8c,0x4414,{0xba,0x73,0x25,0x60,0x53,0xa4,0x91,0x11}};
static const GUID smallResourceTag={0x79068e23,0xdd8c,0x4414,{0xba,0x73,0x25,0x60,0x53,0xa4,0x91,0x12}};
static constexpr bool kSmallImages=false;
struct SmallRatio { uint64_t tag; float ratio; uint64_t serial; };
struct SmallImage {
    uint64_t tag=0,resourceTag=0,bytes=0;
    ID3D11ShaderResourceView* low=nullptr;
    UINT used=0; double built=0;
};
static std::unordered_map<ID3D11Resource*,SmallRatio> smallRatios;
static std::unordered_map<ID3D11ShaderResourceView*,SmallImage> smallImages;
static uint64_t smallSerial,smallBytes;
static UINT smallCount,smallBuildFrame;
static ID3D11PixelShader* smallPS;
static ID3D11Buffer* smallCB;
static ID3D11ShaderResourceView *smallSlots[8],*smallLow[8];
static bool smallBound;
static void SmallBind(bool low);
static void SmallSlotsBegin();
static void SmallSlotsEnd();
static void SmallPrune();
static void SmallRelease();
static void SmallShutdown();
static void SmallSet(UINT start,UINT count,ID3D11ShaderResourceView* const* views);
