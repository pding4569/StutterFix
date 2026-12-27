#pragma once
// 화면 읽기의 자리 계산(grabcut.cpp). 그리기 작업이 자기 몫을 그리기 직전에 부른다(그때는 목록 정렬이 끝나 있다)
bool GrabWanted();
void GrabMatrix(float* out);   // 메인 스레드: 지금 카메라의 월드 -> 화면 행렬
void GrabPlan(char* loop, char* job, const float* matrix);
