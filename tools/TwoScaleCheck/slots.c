#define CINTERFACE
#pragma warning(disable:4201) // Windows SDK의 이름 없는 구조체
#include <d3d11.h>
#include <stddef.h>
// ID3D11DeviceContextVtbl 선언의 오프셋과 실제 가로채기 번호를 대조한다.
#define SLOT(name, n) typedef char slot_##name[(offsetof(ID3D11DeviceContextVtbl,name)/sizeof(void*)==(n))?1:-1]
SLOT(PSSetShaderResources,8);
SLOT(DrawIndexed,12);
SLOT(Draw,13);
SLOT(DrawIndexedInstanced,20);
SLOT(DrawInstanced,21);
SLOT(OMSetRenderTargets,33);
SLOT(DrawAuto,38);
SLOT(DrawIndexedInstancedIndirect,39);
SLOT(DrawInstancedIndirect,40);
SLOT(RSSetViewports,44);
SLOT(RSSetScissorRects,45);
SLOT(CopySubresourceRegion,46);
SLOT(CopyResource,47);
