#pragma once
// D3D 함수표 베끼기(렌더 스레드에서만). 표를 바꿔 끼우는 기능들(CutDraw, BlurLean, BarCut, FilterFuse)이 서로 위에 얹히면 밑의 표가 번갈아 달라진다.
// 표가 달라질 때마다 메모리를 다시 조사(VirtualQuery, 한 번 10us 안팎)하던 것이 프레임당 37us 였다(2026-12-25). 우리 표와 한 번 조사한 표는 길이를 기억해 두고 옮기기만 한다.
#include <windows.h>
#include <cstring>
#include <algorithm>
struct TableBook { struct Row { void** at; size_t slots; bool own; void*** under; bool linked; void*** where; bool (*on)(); bool thin; } rows[16]; int n; };
inline TableBook tableBook;
inline TableBook::Row* TableRow(void** t) { for(int i=0;i<tableBook.n;i++) if(tableBook.rows[i].at==t) return &tableBook.rows[i]; return nullptr; }
inline bool TableIsOwn(void** t) { const auto r=TableRow(t); return r && r->own; }   // 우리 표는 밑의 표에 따라 내용이 바뀌므로 얹을 때마다 다시 옮긴다
// under: 그 표가 밑의 표를 적어 두는 자리, on: 지금 일하는 중인가, thin: 일하는 중에도 그리기 호출은 그대로 넘기는가(띠 자르기는 가위만 다룬다)
inline bool TableOwn(void** t,size_t slots,void*** under,bool (*on)(),bool thin=false) { if(!TableRow(t) && tableBook.n<16) tableBook.rows[tableBook.n++]={t,slots,true,under,false,nullptr,on,thin}; return true; }
// 맨 위에 놓인, 쉬고 있는 우리 표를 모두 걷어낸다. 닫는 차례가 뒤바뀌면(필터 잇기가 흐림 줄이기보다 먼저 닫힘) 쉬는 표가 맨 위에 남고, 그 밑의 기능은 "모르는 표가 얹혀 있다"고 보고
// 매 프레임 쉬었다. 7777 을 세 번째 재생할 때부터 검은 띠 자르기가 한 번도 안 돌아 6% 느려진 까닭(2026-12-27). 누가 닫히든 부르면 남을 수 없다.
inline void TableSettle(void*** o) { for(int i=0;i<16;i++) { auto r=TableRow(*o); if(!r || !r->own || !r->linked || r->where!=o || r->on()) return; r->linked=false; *o=*r->under; } }
// 끼어들 수 있는가. 0 쉼(모르는 표가 우리 위에 얹혀 있음: 다시 끼어들면 서로를 끝없이 부른다), 1 일하는 우리 표 아래에 이미 있음, 2 맨 위에 새로 얹어도 됨
inline int TablePlace(void*** o,void** mine)
{
    TableSettle(o); auto r=TableRow(mine); if(!r) return 0; if(r->linked && r->where!=o) r->linked=false; if(!r->linked) return 2;
    void** t=*o; for(int i=0;i<16;i++) { if(t==mine) return 1; auto k=TableRow(t); if(!k || !k->own || !k->linked) break; t=*k->under; } if(*o!=*r->under) return 0; r->linked=false; return 2;
}
// TablePlace 가 1 일 때, 위의 표들이 그리기를 모두 그대로 넘기는가(쉬는 중이거나 thin). 그러면 그 자리에서 일해도 맨 위에 얹은 것과 같다
inline bool TableThrough(void*** o,void** mine) { void** t=*o; for(int i=0;i<16;i++) { if(t==mine) return true; auto k=TableRow(t); if(!k || !k->own || !k->linked || (!k->thin && k->on())) return false; t=*k->under; } return false; }
inline void TableLink(void*** o,void** mine) { if(auto r=TableRow(mine)) { r->linked=true; r->where=o; } *o=mine; }
// 옮긴 칸 수
inline size_t TableCopy(void** from,void** to,size_t slots)
{
    if(const auto r=TableRow(from)) { const size_t k=std::min(slots,r->slots); memcpy(to,from,k*sizeof(void*)); return k; }
    size_t done=0; const size_t all=512*sizeof(void*); while(done<all) { MEMORY_BASIC_INFORMATION i={}; auto p=reinterpret_cast<unsigned char*>(from)+done; if(!VirtualQuery(p,&i,sizeof(i)) || i.State!=MEM_COMMIT || (i.Protect&(PAGE_GUARD|PAGE_NOACCESS))) break; done+=std::min<size_t>(all-done,static_cast<size_t>(static_cast<unsigned char*>(i.BaseAddress)+i.RegionSize-p)); }
    const size_t readable=done/sizeof(void*); int at=tableBook.n; if(at==16) for(at=0;at<16 && tableBook.rows[at].own;at++) {} else tableBook.n++; if(at<16) tableBook.rows[at]={from,readable,false,nullptr,false,nullptr,nullptr,false}; const size_t k=std::min(slots,readable); memcpy(to,from,k*sizeof(void*)); return k;
}
