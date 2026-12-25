#pragma once
// D3D 함수표 베끼기(렌더 스레드에서만). 표를 바꿔 끼우는 기능들(CutDraw, BlurLean, BarCut, FilterFuse)이 서로 위에 얹히면 밑의 표가 번갈아 달라진다.
// 표가 달라질 때마다 메모리를 다시 조사(VirtualQuery, 한 번 10us 안팎)하던 것이 프레임당 37us 였다(2026-12-25). 우리 표와 한 번 조사한 표는 길이를 기억해 두고 옮기기만 한다.
#include <windows.h>
#include <cstring>
#include <algorithm>
struct TableBook { struct Row { void** at; size_t slots; bool own; } rows[16]; int n; };
inline TableBook tableBook;
inline TableBook::Row* TableRow(void** t) { for(int i=0;i<tableBook.n;i++) if(tableBook.rows[i].at==t) return &tableBook.rows[i]; return nullptr; }
inline bool TableIsOwn(void** t) { const auto r=TableRow(t); return r && r->own; }   // 우리 표는 밑의 표에 따라 내용이 바뀌므로 얹을 때마다 다시 옮긴다
inline bool TableOwn(void** t,size_t slots) { if(!TableRow(t) && tableBook.n<16) tableBook.rows[tableBook.n++]={t,slots,true}; return true; }
// 옮긴 칸 수
inline size_t TableCopy(void** from,void** to,size_t slots)
{
    if(const auto r=TableRow(from)) { const size_t k=std::min(slots,r->slots); memcpy(to,from,k*sizeof(void*)); return k; }
    size_t done=0; const size_t all=512*sizeof(void*); while(done<all) { MEMORY_BASIC_INFORMATION i={}; auto p=reinterpret_cast<unsigned char*>(from)+done; if(!VirtualQuery(p,&i,sizeof(i)) || i.State!=MEM_COMMIT || (i.Protect&(PAGE_GUARD|PAGE_NOACCESS))) break; done+=std::min<size_t>(all-done,static_cast<size_t>(static_cast<unsigned char*>(i.BaseAddress)+i.RegionSize-p)); }
    const size_t readable=done/sizeof(void*); int at=tableBook.n; if(at==16) for(at=0;at<16 && tableBook.rows[at].own;at++) {} else tableBook.n++; if(at<16) tableBook.rows[at]={from,readable,false}; const size_t k=std::min(slots,readable); memcpy(to,from,k*sizeof(void*)); return k;
}
