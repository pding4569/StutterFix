// cutdraw.cpp 가 쓰는 함수표 번호를 SDK 선언으로 확인한다
#define CINTERFACE
#include <windows.h>
#include <stddef.h>
#include <d3d11_1.h>
#define AT(N,F) C_ASSERT(offsetof(ID3D11DeviceContextVtbl,F)==(N)*sizeof(void*));
AT(7,VSSetConstantBuffers)
AT(8,PSSetShaderResources)
AT(9,PSSetShader)
AT(10,PSSetSamplers)
AT(11,VSSetShader)
AT(12,DrawIndexed)
AT(13,Draw)
AT(14,Map)
AT(15,Unmap)
AT(18,IASetVertexBuffers)
AT(19,IASetIndexBuffer)
AT(20,DrawIndexedInstanced)
AT(21,DrawInstanced)
AT(24,IASetPrimitiveTopology)
AT(33,OMSetRenderTargets)
AT(34,OMSetRenderTargetsAndUnorderedAccessViews)
AT(35,OMSetBlendState)
AT(36,OMSetDepthStencilState)
AT(38,DrawAuto)
AT(39,DrawIndexedInstancedIndirect)
AT(40,DrawInstancedIndirect)
AT(41,Dispatch)
AT(42,DispatchIndirect)
AT(43,RSSetState)
AT(44,RSSetViewports)
AT(45,RSSetScissorRects)
AT(46,CopySubresourceRegion)
AT(47,CopyResource)
AT(48,UpdateSubresource)
AT(58,ExecuteCommandList)
AT(110,ClearState)
AT(111,Flush)
C_ASSERT(offsetof(ID3D11DeviceContext1Vtbl,VSSetConstantBuffers1)==119*sizeof(void*));
