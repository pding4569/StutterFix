#if DEV || AUTOTEST
using System.Runtime.InteropServices;

namespace StutterFix
{
    // 진단: 한 프레임 사이에 캐시(L3)가 얼마나 밀려나는지. 작은 버퍼를 프레임마다 다시 읽어 줄 하나에 걸린 시간을 잰다.
    // L1/L2 에 남아 있으면 1~4ns, L3 면 10~20ns, 밀려나 메모리까지 가면 70ns 넘게 나온다. 자리(어느 단계 바로 앞)를 골라 비교한다.
    internal static unsafe class CacheProbe
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_cache_probe(int lines, uint* slow);
        private static int lines, frames; private static string at = "", from = ""; private static double sum; private static long slowLines;
        internal static void Here(string where)
        {
            if (lines == 0) return; uint slow = 0; if (where == from) { sf_cache_probe(lines, &slow); return; } if (where != at) return; int v = sf_cache_probe(lines, &slow); if (v < 0) return; sum += v / 100.0; slowLines += slow; frames++;
        }
        // cacheprobe <자리> <줄 수> | cacheprobe off
        internal static string Command(string a)
        {
            if (a == "off") { var s = (from == "" ? "한 프레임 뒤 " : from + ">") + at + " " + lines * 64 / 1024 + "KB: 줄당 " + (sum / System.Math.Max(1, frames)).ToString("F1") + "ns, 느린 줄 " + (100.0 * slowLines / System.Math.Max(1L, (long)frames * lines)).ToString("F0") + "% (" + frames + "프레임)"; lines = 0; return s; }
            // 자리는 tick(모드 갱신) update(스크립트 Update 뒤) late(LateUpdate 앞) cull(카메라 그리기 앞). a>b 는 a 에서 읽어 두고 b 에서 잰다(그 사이에 밀려난 몫)
            var p = a.Split(' '); int gt = p[0].IndexOf('>'); from = gt < 0 ? "" : p[0].Substring(0, gt); at = p[0].Substring(gt + 1); frames = 0; sum = 0; slowLines = 0; lines = p.Length > 1 ? int.Parse(p[1]) : 1024; return "시작 " + at + " " + lines;
        }
    }
}
#endif
