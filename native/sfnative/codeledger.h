// 우리 기능들이 고쳐 놓은 엔진 코드의 원래 바이트 장부 (2026-12-27)
//
// 엔진 함수에 손대는 기능은 저마다 "내가 아는 그 코드인가"를 지문으로 확인한다. 그런데 앞서 켜진 우리 기능이 그 함수의 첫 명령을 바꿔 놓으면 뒤의 기능은 모르는 코드로 보고 스스로 꺼진다
// (실제로 있었던 일: 재질 이름 빨리 찾기가 켜진 뒤 타일 색 묶음이 꺼져 PLUM 566초가 573 -> 515 FPS). 그래서 고치는 쪽은 장부에 적고, 지문은 원래 바이트로 낸다. 우리가 적지 않은 변경은 그대로 "모르는 코드"다.
#pragma once
void CodeNote(const void* at, const void* before, const void* after, unsigned n);   // 이 자리를 before 에서 after 로 바꿀 것이다(바꾸기 전에 한 번)
unsigned long long CodeHash(const void* at, unsigned n, const void* skip = nullptr, unsigned skipped = 0);   // FNV-1a 64, 우리가 바꾼 바이트는 원래 값으로. skip 자리는 0으로 본다
bool CodeTaken(const void* at, unsigned n);                                         // 지금 우리 기능이 고쳐 놓은 자리가 섞여 있나. 여기에 또 끼어들면 안 된다
