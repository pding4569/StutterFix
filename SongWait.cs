using System;

namespace StutterFix
{
    // 노래(파일에서 조금씩 읽는 소리)를 걸거나 위치를 옮길 때 소리 엔진이 읽기를 기다리는 시간을 줄인다.
    // FMOD 는 "아직 읽는 중이면 10ms 자고 다시 본다"를 되풀이한다. 실제 읽기는 훨씬 빨리 끝나는데도 한 번 걸리면 10ms, 재생을 누를 때 세 번이면 30ms 였다
    // (HELLO 2026, 재생을 누른 뒤 첫 프레임 44.8ms 중 29.7ms, 2026-12-27). 자는 길이만 1ms 로 바꾼다. 기다리는 조건·읽는 내용·소리는 그대로다.
    internal static class SongWait
    {
        private const int Sleep = 0x17B9040;   // FMOD_OS_Time_Sleep
        // 기다리는 쪽: File::checkBufferedStatus 두 곳, File::seekAndReset, File::close. 읽어 주는 쪽: UserFile::reallyAsyncRead (유니티가 다 읽었는지 10ms 마다 보고 나서야 알려 준다.
        // 이 자리를 빼면 기다리는 쪽만 자주 볼 뿐 그대로 44ms 였다). 모두 mov ecx, 10; call Sleep
        private static readonly int[] places = { 0x17BA7D0, 0x17BA810, 0x17BBEA6, 0x17BA9E0, 0x17E2A56 };
        // 파일 스레드를 만들 때 정하는 쉬는 시간(File::enableDoubleBuffer, mov dword [rsp+40h], 10). 읽기를 부탁해도 이 스레드가 깨어날 때까지 기다린다: 10 -> 2ms
        private const int Period = 0x17BAD23; private static byte[] Rest(byte ms) { return new byte[] { 0xC7, 0x44, 0x24, 0x40, ms, 0, 0, 0 }; }
        private static readonly byte[] ten = { 10 }, one = { 1 }, two = { 2 };
        private static bool on, failed; internal static bool Active { get { return on; } }

        internal static void SetEnabled(bool want)
        {
            if (want == on || failed) return;
            try
            {
                if (want) foreach (var p in places) if (!EnginePatch.Same(p, Code(p, 10))) { failed = true; Lg.I("[노래 읽기] 쓰지 않음: 엔진 코드가 다름 " + p.ToString("X")); return; }
                if (want && !EnginePatch.Same(Period, Rest(10))) { failed = true; Lg.I("[노래 읽기] 쓰지 않음: 엔진 코드가 다름 " + Period.ToString("X")); return; }
                int n = 0; if (EnginePatch.Same(Period, Rest((byte)(want ? 10 : 2))) && EnginePatch.Swap(Period + 4, want ? ten : two, want ? two : ten)) n++; foreach (var p in places) if (EnginePatch.Same(p, Code(p, (byte)(want ? 10 : 1))) && EnginePatch.Swap(p + 1, want ? ten : one, want ? one : ten)) n++;
                on = want; Lg.I("[노래 읽기] 기다리는 간격 " + (want ? "10 -> 1ms " : "원래대로 ") + n + "곳");
            }
            catch (Exception ex) { failed = true; Lg.I("[노래 읽기] 쓰지 않음: " + ex.Message); }
        }
        private static byte[] Code(int at, byte ms)
        {
            var b = new byte[10]; b[0] = 0xB9; b[1] = ms; b[5] = 0xE8; BitConverter.GetBytes(Sleep - (at + 10)).CopyTo(b, 6); return b;
        }
        internal static void Shutdown() { SetEnabled(false); }
    }
}
