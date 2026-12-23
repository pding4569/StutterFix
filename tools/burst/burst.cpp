// 바깥 프로그램(브라우저, 메신저 창)이 순간적으로 CPU 나 GPU 를 쓰는 상황을 똑같이 되풀이한다.
// burst cpu <스레드> <바쁜 ms> <주기 ms> <초> | burst gpu <한번 도는 양> <묶음 수> <주기 ms> <초>
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>
#include <d3d11.h>
#include <d3dcompiler.h>
static double Now() { static LARGE_INTEGER f; if (!f.QuadPart) QueryPerformanceFrequency(&f); LARGE_INTEGER q; QueryPerformanceCounter(&q); return double(q.QuadPart) / f.QuadPart * 1000; }
static HANDLE wake[64]; static volatile double until; static volatile bool stop;
static DWORD WINAPI Work(void* p)
{
    size_t n = (4u << 20) / 8; std::vector<unsigned long long> m(n, 1); unsigned long long x = (size_t)p * 7919 + 1;
    while (!stop) { WaitForSingleObject(wake[(size_t)p], INFINITE); while (Now() < until) for (int i = 0; i < 2000; i++) { x = x * 6364136223846793005ull + 1442695040888963407ull; m[(x >> 33) % n] += x; } }
    return (DWORD)x;
}
int main(int c, char** v)
{
    timeBeginPeriod(1);
    if (c > 5 && !strcmp(v[1], "cpu"))
    {
        int t = atoi(v[2]); double busy = atof(v[3]), per = atof(v[4]), sec = atof(v[5]); for (int i = 0; i < t; i++) { wake[i] = CreateEventW(0, 0, 0, 0); CreateThread(0, 0, Work, (void*)(size_t)i, 0, 0); }
        double s = Now(); int k = 0; while (Now() - s < sec * 1000) { until = Now() + busy; for (int i = 0; i < t; i++) SetEvent(wake[i]); k++; double nx = s + k * per + (k * 37 % 97); double w = nx - Now(); if (w > 0) Sleep((DWORD)w); }
        printf("cpu %d번\n", k); return 0;
    }
    if (c > 5 && !strcmp(v[1], "gpu"))
    {
        int loops = atoi(v[2]), n = atoi(v[3]); double per = atof(v[4]), sec = atof(v[5]); ID3D11Device* d = 0; ID3D11DeviceContext* x = 0; if (FAILED(D3D11CreateDevice(0, D3D_DRIVER_TYPE_HARDWARE, 0, 0, 0, 0, D3D11_SDK_VERSION, &d, 0, &x))) return 2;
        char src[600]; sprintf(src, "RWStructuredBuffer<float> o:register(u0);[numthreads(64,1,1)]void main(uint3 i:SV_DispatchThreadID){float a=i.x;[loop]for(int k=0;k<%d;k++)a=sin(a)*1.7+cos(a+k);o[i.x]=a;}", loops);
        ID3DBlob *b = 0, *e = 0; if (FAILED(D3DCompile(src, strlen(src), 0, 0, 0, "main", "cs_5_0", 0, 0, &b, &e))) { puts((char*)e->GetBufferPointer()); return 3; }
        ID3D11ComputeShader* cs = 0; d->CreateComputeShader(b->GetBufferPointer(), b->GetBufferSize(), 0, &cs);
        D3D11_BUFFER_DESC bd = { 65536 * 4, D3D11_USAGE_DEFAULT, D3D11_BIND_UNORDERED_ACCESS, 0, D3D11_RESOURCE_MISC_BUFFER_STRUCTURED, 4 }; ID3D11Buffer* buf = 0; d->CreateBuffer(&bd, 0, &buf); ID3D11UnorderedAccessView* u = 0; d->CreateUnorderedAccessView(buf, 0, &u);
        D3D11_QUERY_DESC qd = { D3D11_QUERY_EVENT, 0 }; ID3D11Query* q = 0; d->CreateQuery(&qd, &q); x->CSSetShader(cs, 0, 0); x->CSSetUnorderedAccessViews(0, 1, &u, 0);
        double s = Now(), sum = 0, mx = 0; int k = 0; while (Now() - s < sec * 1000)
        { double a = Now(); for (int i = 0; i < n; i++) { x->Dispatch(1024, 1, 1); x->Flush(); } x->End(q); x->Flush(); BOOL r; while (x->GetData(q, &r, 4, 0) == S_FALSE) Sleep(1); double g = Now() - a; sum += g; if (g > mx) mx = g; k++; double w = s + k * per + (k * 37 % 97) - Now(); if (w > 0) Sleep((DWORD)w); }
        printf("gpu %d번, 한 번 평균 %.1fms 최대 %.1fms\n", k, sum / k, mx); return 0;
    }
    if (c > 5 && !strcmp(v[1], "enc")) // enc <스레드> <한 장 일 ms> <초> <기록> : 60장/초 녹화 프로그램 흉내. 정해진 양의 일을 끝내는 데 걸린 시간을 적는다
    {
        static long long units; static volatile LONG left; static HANDLE done = CreateEventW(0, 0, 0, 0); int t = atoi(v[2]); double ms = atof(v[3]), sec = atof(v[4]);
        struct W { static unsigned long long Run(long long n, size_t seed) { static thread_local std::vector<unsigned long long> m((1u << 20) / 8, 1); unsigned long long x = seed; for (long long i = 0; i < n; i++) { x = x * 6364136223846793005ull + 1442695040888963407ull; m[(x >> 33) % m.size()] += x; } return x; }
            static DWORD WINAPI Go(void* p) { unsigned long long x = 0; for (;;) { WaitForSingleObject(wake[(size_t)p], INFINITE); x += Run(units, (size_t)p + 1); if (!InterlockedDecrement(&left)) SetEvent(done); } return (DWORD)x; } };
        double best = 1e9; volatile unsigned long long keep = 0; for (int i = 0; i < 20; i++) { double a = Now(); keep += W::Run(1000000, 3); double d = Now() - a; if (d < best) best = d; } units = (long long)(1000000 * ms / best);
        for (int i = 0; i < t; i++) { wake[i] = CreateEventW(0, 0, 0, 0); CreateThread(0, 0, W::Go, (void*)(size_t)i, 0, 0); }
        FILE* f = fopen(v[5], "w"); fprintf(f, "unix_ms,ms\n"); double s = Now(); for (long long k = 0; Now() - s < sec * 1000; k++)
        { double w = s + k * 1000.0 / 60 - Now(); if (w > 0) Sleep((DWORD)w); else if (w < -1000.0 / 60) continue; double a = Now(); left = t; for (int i = 0; i < t; i++) SetEvent(wake[i]); WaitForSingleObject(done, INFINITE); FILETIME ft; GetSystemTimePreciseAsFileTime(&ft); fprintf(f, "%llu,%.2f\n", (((ULONGLONG)ft.dwHighDateTime << 32 | ft.dwLowDateTime) - 116444736000000000ULL) / 10000, Now() - a); }
        fclose(f); return 0;
    }
    return 1;
}
