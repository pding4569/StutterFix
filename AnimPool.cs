using System;
using System.Diagnostics;
using DG.Tweening;

namespace StutterFix
{
    // 타일·장식 이동 효과가 곡 중에 새로 만드는 객체(꺼진 DOTween 표, 기록)를 곡 준비 때 미리 만들어 둔다.
    // DD 280~292초 표본: 장식 이동 효과 10ms 중 2~4ms 가 DecoAnim.NewRec 이고, 안쪽은 객체 할당(object_new)이었다.
    // 미리 만든 것도 같은 생성자로 만든 새 객체라 값이 같다. 한 번 꺼낸 것은 되돌려 받지 않는다(다시 쓰기는 예전처럼 같은 칸에서만).
    // 다 쓰면 예전처럼 그 자리에서 만든다. 메인 스레드에서만 부른다.
    internal static class AnimPool
    {
        private const int ProxyMax = 32000, DecoMax = 24000, FloorMax = 12000, RefillPerFrame = 32;
        // 기본 끔(2026-12-20). 전체 곡 비교(DD·Lost Requiem, 켬·끔 각 2판)에서 평균 FPS 와 큰 프레임은 그대로였고
        // (DD 221.4초 11 -> 9.4ms 한 곳만 차이), 곡 준비에 14.5ms 와 객체 6만 8천 개의 메모리만 더 들었다.
        internal static bool Enabled = false;
        private static readonly Tween[] proxy = new Tween[ProxyMax];
        private static readonly DecoAnim.Rec[] deco = new DecoAnim.Rec[DecoMax];
        private static readonly FloorAnim.Rec[] floor = new FloorAnim.Rec[FloorMax];
        private static int proxies, decos, floors;
        private static bool filled;
        internal static long Hits, Misses, MissProxy, MissDeco, MissFloor; internal static double FillMs;
        internal static string Status { get { return (Enabled ? "켬" : "끔") + " 꺼내 씀 " + Hits + " 새로 만듦 " + Misses + "(표 " + MissProxy + " 장식 " + MissDeco + " 타일 " + MissFloor + ") | 남음 표 " + proxies + " 장식 " + decos + " 타일 " + floors + " | 채우기 " + FillMs.ToString("F1") + "ms"; } }

        internal static Tween Proxy()
        {
            if (!Enabled || proxies == 0) { Misses++; MissProxy++; return FloorAnim.NewProxy(); }
            Hits++; var t = proxy[--proxies]; proxy[proxies] = null; return t;
        }
        internal static DecoAnim.Rec Deco()
        {
            if (!Enabled || decos == 0) { Misses++; MissDeco++; return new DecoAnim.Rec(); }
            Hits++; var r = deco[--decos]; deco[decos] = null; return r;
        }
        internal static FloorAnim.Rec Floor()
        {
            if (!Enabled || floors == 0) { Misses++; MissFloor++; return new FloorAnim.Rec(); }
            Hits++; var r = floor[--floors]; floor[floors] = null; return r;
        }

        // 곡 준비(타일에 이벤트를 붙인 뒤) 때. 이미 차 있으면 바로 끝난다.
        internal static void Fill()
        {
            if (!Enabled) return;
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                while (proxies < ProxyMax) { proxy[proxies] = FloorAnim.NewProxy(); proxies++; }
                while (decos < DecoMax) { deco[decos] = new DecoAnim.Rec(); decos++; }
                while (floors < FloorMax) { floor[floors] = new FloorAnim.Rec(); floors++; }
                FillMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; filled = true;
            }
            catch (Exception ex) { Enabled = false; Lg.I("[효과 객체] 미리 만들기 실패, 예전처럼 함: " + ex.Message); }
        }
        // 곡 중에는 쓴 만큼만 프레임마다 조금씩 채운다
        internal static void Tick()
        {
            if (!filled || !Enabled || !Hitch.Playing) return;
            // 종류마다 따로 채운다. 예전에는 공용 표를 다 채운 뒤에 장식 기록을 채워, 장식 효과가 몰리는 맵에서 장식 쪽이 먼저 바닥났다
            // (DD 42만 7천 개 중 17만 8천 개를 곡 중에 새로 만듦).
            for (int i = 0; i < RefillPerFrame && proxies < ProxyMax; i++) { proxy[proxies] = FloorAnim.NewProxy(); proxies++; }
            for (int i = 0; i < RefillPerFrame && decos < DecoMax; i++) { deco[decos] = new DecoAnim.Rec(); decos++; }
            for (int i = 0; i < RefillPerFrame && floors < FloorMax; i++) { floor[floors] = new FloorAnim.Rec(); floors++; }
        }
        internal static void Release()
        {
            Array.Clear(proxy, 0, proxies); Array.Clear(deco, 0, decos); Array.Clear(floor, 0, floors);
            proxies = decos = floors = 0; filled = false;
        }
    }
}
