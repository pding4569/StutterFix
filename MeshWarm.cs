using System;
using System.Collections.Generic;
using System.Diagnostics;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 타일 색 바꾸기 효과가 곡 중에 만들 타일 메시를 재생 준비 때 미리 만들어 두기.
    //
    // 2026-10-04 Windflower(게임 화면) 94.7초·99.0초 42ms: 엔진 단계 LateUpdate 33ms = scrController.LateUpdate 의 FloorMesh.UpdateAllRequired.
    // 타일 색 바꾸기(ffxRecolorFloorPlus)가 스타일을 바꾸면 타일마다 SetTrackStyle 이 메시 길이·폭을 바꾸고, 다음 LateUpdate 에서 메시를
    // 다시 고른다. 메시는 "각도0,각도1,폭,길이,곡선점수" 문자열 키로 캐시되는데(FloorMesh.cache, 지우지 않음), 처음 보는 키는 새로 만든다
    // (하나 약 45us). 99.0초: 1,102개 중 604개를 새로 만들어 31.8ms. 같은 1,102개를 다시 고를 때(모두 캐시)는 3.7ms.
    //
    // 재생 준비(ApplyEventsToFloors) 끝에, 붙은 색 바꾸기 효과 중 SetTrackStyle 을 부르는 것(스타일·타일 그림·그림 배율 사용)의 범위 타일마다
    // 곡 중에 생길 키를 게임과 같은 계산으로 구해(UpdateAngle 의 각도·곡선점수, SetTrackStyle 의 길이·폭, 속성의 "거의 같으면 안 바꿈"까지)
    // 캐시에 없는 것만 숨긴 FloorMesh 하나로 만든다. GetPositions/GenerateMesh 는 그 객체의 필드(각도, 폭, 길이, 곡선점수, 스프라이트,
    // 육각형, 인셋)만 읽으므로(IL 확인) 그 타일이 곡 중에 만들었을 것과 같은 메시가 같은 키로 들어간다. 키에 없는 값(육각형, 인셋)이
    // 타일마다 다르면 하지 않는다(어느 타일이 먼저 만드느냐에 따라 내용이 달라질 수 있어서). 모두 같으면 그 값으로 만든다. 보석 스타일(sprite 키)과 자유 이동 타일도 건너뛴다.
    internal static class MeshWarm
    {
        internal static bool Enabled = true;
        internal static long Made;
        private static GameObject go;
        private static FloorMesh scratch;
        private static readonly AccessTools.FieldRef<FloorMesh, float> a0Ref = AccessTools.FieldRefAccess<FloorMesh, float>("angle0");
        private static readonly AccessTools.FieldRef<FloorMesh, float> a1Ref = AccessTools.FieldRefAccess<FloorMesh, float>("angle1");
        private static readonly AccessTools.FieldRef<FloorMesh, float> wRef = AccessTools.FieldRefAccess<FloorMesh, float>("width");
        private static readonly AccessTools.FieldRef<FloorMesh, float> lRef = AccessTools.FieldRefAccess<FloorMesh, float>("length");
        private static readonly AccessTools.FieldRef<FloorMesh, int> cpRef = AccessTools.FieldRefAccess<FloorMesh, int>("curvaturePoints");
        private static readonly AccessTools.FieldRef<FloorMesh, bool> sprRef = AccessTools.FieldRefAccess<FloorMesh, bool>("isSprite");
        private static readonly AccessTools.FieldRef<FloorMesh, bool> hexRef = AccessTools.FieldRefAccess<FloorMesh, bool>("isHexagon");
        private static readonly AccessTools.FieldRef<FloorMesh, bool> finRef = AccessTools.FieldRefAccess<FloorMesh, bool>("useFInset2");
        private delegate void GetPos(FloorMesh m, float a0, float a1, float w, float l, int cp);
        private static GetPos getPositions;
        private static bool fin;   // 이 맵 타일들의 인셋 값 (모두 같을 때만 미리 만든다)
        private static readonly HashSet<long> seen = new HashSet<long>();
        private static List<scrFloor> lastFloors; private static long lastFp; private static int lastCache;
        internal static void ForgetLevel() { lastFloors = null; lastFp = 0; }

        internal static void Install(Harmony h)
        {
            var gp = AccessTools.Method(typeof(FloorMesh), "GetPositions", new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(int) });
            var aetf = AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors", new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) });
            if (gp == null || aetf == null) { Lg.I("[타일 메시] 게임 코드 모양이 달라 미리 만들기 안 함"); return; }
            getPositions = AccessTools.MethodDelegate<GetPos>(gp);
            h.Patch(aetf, postfix: new HarmonyMethod(typeof(MeshWarm), nameof(Postfix)) { priority = Priority.Last });
            var sm = AccessTools.Method(typeof(scrConductor), "StartMusic");
            if (sm != null) h.Patch(sm, prefix: new HarmonyMethod(typeof(MeshWarm), nameof(MusicStartPrefix)));
            else GameDefer = false;   // 마저 할 곳이 없으면 미루지 않는다
        }

        public static void Postfix()
        {
            AnimPool.Fill();
            if (!Enabled) return;
            try { Run(GameDefer && Idle && !ADOBase.isLevelEditor && !Hitch.Playing); } catch (Exception ex) { Lg.I("[타일 메시] 미리 만들기 실패: " + ex.Message); }
        }

        // 게임 화면(목록에서 연 맵): 맵 열기 프레임에서 하지 않고, 열린 뒤 키를 기다리는 프레임에 나눠 한다(GameTick).
        // 다 못 했으면 음악 시작(scrConductor.StartMusic) 때 마저 한다(FinishGame). HELLO 열기 프레임의 미리 만들기 약 160ms.
        // 게임 화면은 키를 누르기 전, 맵이 열리자마자 Hitch 의 "곡 시작" 이 된다(그때 마저 하면 바로 다음 프레임으로 옮겨질 뿐이었다).
        internal static bool GameDefer = true;
        static bool gamePending, musicStarted;
        internal static bool GamePending => gamePending && idle != null && idle.Game;
        public static void MusicStartPrefix() { musicStarted = true; LoadFix.FpWarmStop(); FinishGame(); }
        internal static void GameTick()
        {
            if (!gamePending || idle == null || musicStarted) return;
            IdleStep(4.0);
            if (idle == null) gamePending = false;
        }
        internal static void FinishGame()
        {
            if (!gamePending) return;
            gamePending = false;
            try { if (idle != null) IdleStep(double.MaxValue); else Run(false); } catch (Exception ex) { Lg.I("[타일 메시] 곡 시작 때 마저 만들기 실패: " + ex.Message); }
        }

        private static void Run(bool defer = false)
        {
            var lm = ADOBase.lm;
            var ctrl = ADOBase.controller;
            if (lm == null || ctrl == null || lm.listFloors == null) { if (Edition.Dev) Lg.I("[타일 메시] 레벨 없음"); return; }
            var floors = lm.listFloors;
            if (!Shape(floors)) return;
            // 같은 타일 목록에 같은 효과 구성이면(에디터 재생·나가기를 되풀이) 키는 이미 다 캐시에 있다. 키 문자열을 다시 만들지 않는다.
            long fp = floors.Count; int rcs = 0; List<ffxRecolorFloorPlus> list = defer ? new List<ffxRecolorFloorPlus>() : null;
            for (int fi = 0; fi < floors.Count; fi++)
            {
                var fl = floors[fi];
                if (fl == null || fl.plusEffects == null) continue;
                for (int k = 0; k < fl.plusEffects.Count; k++)
                {
                    var rc = fl.plusEffects[k] as ffxRecolorFloorPlus;
                    if ((object)rc == null) continue;
                    Mix(ref fp, rc); rcs++; list?.Add(rc);
                }
            }
            // 색 바꾸기 효과가 없는 판(편집 화면으로 나가기의 효과 붙이기 등)은 만들 것도 없고 기록도 건드리지 않는다.
            // 이전에는 나가기마다 기록이 "효과 0개"로 덮여 다음 재생에서 매번 다시 훑었다(Lost 30ms, HELLO 35ms, 새 메시 0개).
            if (rcs == 0) return;
            if (ReferenceEquals(floors, lastFloors) && fp == lastFp && FloorMesh.cache.Count >= lastCache) return;
            if (defer)
            {
                IdleStart(floors, list);
                if (idle != null) { gamePending = true; musicStarted = false; idle.Game = true; return; }
            }
            RunBody(floors, fp);
        }

        private static void Mix(ref long fp, ffxRecolorFloorPlus rc)
        {
            // 순서와 무관하게 더한다(되돌려 쓴 효과는 재생마다 타일 효과 목록 순서가 달라질 수 있어 두 번째 재생부터 매번 다시 훑었다, Lost 30ms)
            unchecked
            {
                long h = rc.start; h = h * 31 + rc.end; h = h * 31 + rc.gapLength; h = h * 31 + (int)rc.style; h = h * 31 + (rc.usedStyle ? 1 : 0) + (rc.usedTrackTexture ? 2 : 0) + (rc.usedTrackTextureScale ? 4 : 0);
                h ^= (long)((ulong)h >> 29); h *= -4658895280553007687L; h ^= (long)((ulong)h >> 32);
                fp += h;
            }
        }

        // 키에 없는 값(육각형, 인셋)이 타일마다 다르면 같은 키를 어느 타일이 먼저 만드느냐에 따라 내용이 달라진다.
        // 육각형 타일이 있으면 하지 않고, 인셋은 모든 타일이 같은 값일 때 그 값으로 만든다.
        private static bool Shape(List<scrFloor> floors)
        {
            int finT = 0, finF = 0;
            for (int i = 0; i < floors.Count; i++)
            {
                var fmr = floors[i] == null ? null : floors[i].floorRenderer as FloorMeshRenderer;
                if (fmr == null || fmr.floorMesh == null) continue;
                if (hexRef(fmr.floorMesh)) { if (Edition.Dev) Lg.I("[타일 메시] 육각형 타일이 있어 미리 만들기 안 함 (타일 " + i + ")"); return false; }
                if (finRef(fmr.floorMesh)) finT++; else finF++;
            }
            if (finT > 0 && finF > 0) { if (Edition.Dev) Lg.I("[타일 메시] 인셋 값이 타일마다 달라 미리 만들기 안 함 (켬 " + finT + ", 끔 " + finF + ")"); return false; }
            fin = finT > 0;
            return true;
        }

        // 편집 화면의 쉬는 프레임에 미리 (2026-12-21, FfxPrepark 가 미리 붙여 값을 푼 타일 색 효과로). 첫 재생의 미리 만들기가 Lost 107ms 였다.
        // 메시 캐시는 키(각도·폭·길이·곡선점수)로만 정해지는 내용이라 미리 만들어 둔 것이 틀릴 수는 없다(예측이 틀리면 재생 때 마저 만든다).
        // 다 만들면 그 효과 구성의 지문을 남겨, 재생 때 같은 구성이면 다시 훑지 않는다(에디터 재생을 되풀이할 때와 같은 판단).
        internal static bool Idle = true;
        private sealed class IdleJob { public List<scrFloor> Floors; public List<ffxRecolorFloorPlus> Rc; public int E, Tile = -1, Made, Tiles, Steps; public long Fp; public double Ms; public bool Game; }
        private static IdleJob idle;
        private static readonly HashSet<long> idleSeen = new HashSet<long>();
        internal static void IdleStart(List<scrFloor> floors, List<ffxRecolorFloorPlus> rcs)
        {
            idle = null;
            if (!Enabled || !Idle || getPositions == null || floors == null || rcs == null || ADOBase.controller == null || !Shape(floors)) return;
            long fp = floors.Count;
            foreach (var rc in rcs) Mix(ref fp, rc);
            idleSeen.Clear();
            idle = new IdleJob { Floors = floors, Rc = rcs, Fp = fp };
        }
        internal static void IdleCancel() { idle = null; }
        internal static void IdleStep(double budgetMs)
        {
            var j = idle; if (j == null) return;
            var ctrl = ADOBase.controller; if (ctrl == null) { idle = null; return; }
            var sw = Stopwatch.StartNew(); j.Steps++;
            Vector2 dim = ctrl.baseFloorDimensions;
            var floors = j.Floors;
            while (j.E < j.Rc.Count)
            {
                var rc = j.Rc[j.E];
                bool calls = (object)rc != null && rc != null && (rc.usedStyle || (rc.usedTrackTexture && !string.IsNullOrEmpty(rc.trackTexture)) || rc.usedTrackTextureScale);
                if (!calls || rc.style == TrackStyle.Gems) { j.E++; j.Tile = -1; continue; }
                int s = Math.Min(rc.start, rc.end), e = Math.Max(rc.start, rc.end);
                if (s < 0) s = 0;
                int i = j.Tile < 0 ? s : j.Tile;
                for (; i <= e && i < floors.Count; i += 1 + Math.Max(0, rc.gapLength))
                {
                    if (!idleSeen.Add(((long)i << 8) | (uint)(int)rc.style)) continue;
                    var fl = floors[i]; if (ReferenceEquals(fl, null) || fl == null) continue;
                    j.Tiles++;
                    if (Warm(fl, rc.style, dim)) j.Made++;
                    if (sw.Elapsed.TotalMilliseconds > budgetMs) { j.Tile = i + 1 + Math.Max(0, rc.gapLength); j.Ms += sw.Elapsed.TotalMilliseconds; return; }
                }
                j.E++; j.Tile = -1;
            }
            j.Ms += sw.Elapsed.TotalMilliseconds;
            Made += j.Made;
            lastFloors = floors; lastFp = j.Fp; lastCache = FloorMesh.cache.Count;
            Lg.I(string.Format("[타일 메시] {4}: 타일·스타일 {0}가지 -> 새 메시 {1}개 {2:F0}ms, {5}번에 나눔 (캐시 {3}개)", j.Tiles, j.Made, j.Ms, FloorMesh.cache.Count,
                j.Game ? (musicStarted ? "게임 화면, 음악 시작 때 마저" : "게임 화면, 열린 뒤 쉬는 프레임에 미리") : "편집 화면에서 미리", j.Steps));
            idle = null;
        }

        private static void RunBody(List<scrFloor> floors, long fp)
        {
            var ctrl = ADOBase.controller;
            long t0 = Stopwatch.GetTimestamp();
            Vector2 dim = ctrl.baseFloorDimensions;
            int effects = 0, tiles = 0, made = 0;
            seen.Clear();
            for (int fi = 0; fi < floors.Count; fi++)
            {
                var fl = floors[fi];
                if (fl == null || fl.plusEffects == null) continue;
                for (int k = 0; k < fl.plusEffects.Count; k++)
                {
                    var rc = fl.plusEffects[k] as ffxRecolorFloorPlus;
                    if ((object)rc == null) continue;
                    bool calls = rc.usedStyle || (rc.usedTrackTexture && !string.IsNullOrEmpty(rc.trackTexture)) || rc.usedTrackTextureScale;
                    if (!calls || rc.style == TrackStyle.Gems) continue;
                    effects++;
                    int s = Math.Min(rc.start, rc.end), e = Math.Max(rc.start, rc.end);
                    if (s < 0) s = 0;
                    for (int i = s; i <= e && i < floors.Count; i += 1 + Math.Max(0, rc.gapLength))
                    {
                        // 같은 타일·같은 스타일은 키가 같다(키 문자열 만들기가 비싸서 한 번만). PLUM MEGAMIX: 효과 663개가 8만 8천 칸
                        if (!seen.Add(((long)i << 8) | (uint)(int)rc.style)) continue;
                        tiles++;
                        if (Warm(floors[i], rc.style, dim)) made++;
                    }
                }
            }
            Made += made;
            lastFloors = floors; lastFp = fp; lastCache = FloorMesh.cache.Count;
            if (made > 0 || Edition.Dev)
                Lg.I(string.Format("[타일 메시] 색 바꾸기 효과 {0}개, 타일·스타일 {1}가지 -> 새로 미리 만든 메시 {2}개 {3:F0}ms (캐시 {4}개)",
                    effects, tiles, made, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency, FloorMesh.cache.Count));
        }

        // 곡 중 RecolorFloor 가 이 타일에 하는 것: UpdateAngle(false) -> SetTrackStyle(style) -> (다음 LateUpdate) UpdateMesh
        private static bool Warm(scrFloor fl, TrackStyle style, Vector2 dim)
        {
            if (fl == null || fl.freeroamGenerated || fl.freeroamArea != null) return false;
            var fmr = fl.floorRenderer as FloorMeshRenderer;
            if (fmr == null || fmr.floorMesh == null) return false;
            var fm = fmr.floorMesh;
            // UpdateAngle: SetAngle(num, num2) -> _angle0/_angle1 (거의 같으면 그대로), _curvaturePoints
            float n0 = (MathF.PI / 2f - (float)fl.entryangle) % (MathF.PI * 2f);
            float n1 = (MathF.PI / 2f - (float)fl.exitangle) % (MathF.PI * 2f);
            float ang0 = (n0 + 0f) * 57.29578f;
            float ang1 = n1 * 57.29578f;
            float a0 = Mathf.Approximately(ang0, a0Ref(fm)) ? a0Ref(fm) : ang0;
            float a1 = Mathf.Approximately(ang1, a1Ref(fm)) ? a1Ref(fm) : ang1;
            int cp = fl.midSpin ? 3 : 40;
            // SetTrackStyle 의 길이·폭
            float x = dim.x, y = dim.y;
            float num = (x + 0.03f) * fl.lengthMult;
            float width = (y + 0.0375f) * fl.widthMult;
            switch (style)
            {
                case TrackStyle.Basic: break;
                case TrackStyle.Minimal: num /= fl.lengthMult; num -= 0.03f; num *= fl.lengthMult; break;
                case TrackStyle.Neon: break;
                case TrackStyle.NeonLight: break;
                default: num = x * fl.lengthMult; width = y * fl.widthMult; break;
            }
            float len = Mathf.Approximately(num, lRef(fm)) ? lRef(fm) : num;
            float wid = Mathf.Approximately(width, wRef(fm)) ? wRef(fm) : width;
            // FloorMesh.UpdateMesh 와 같은 모양. 같은 값(비트)이면 같은 글자열이라 이번 실행에서 만든 것을 다시 쓴다(12-16: Arche 1만 6천 칸, 대부분 같은 각도)
            var kv = new KeyVals(a0, a1, wid, len, cp); string key;
            if (!keyMemo.TryGetValue(kv, out key) || !ReferenceEquals(keyCulture, System.Globalization.CultureInfo.CurrentCulture))
            {
                if (!ReferenceEquals(keyCulture, System.Globalization.CultureInfo.CurrentCulture)) { keyMemo.Clear(); keyCulture = System.Globalization.CultureInfo.CurrentCulture; }
                key = string.Format("{0},{1},{2},{3},{4}", a0, a1, wid, len, cp);
                if (keyMemo.Count < 200000) keyMemo[kv] = key;
            }
            if (FloorMesh.cache.ContainsKey(key)) return false;
            var m = Scratch();
            a0Ref(m) = a0; a1Ref(m) = a1; wRef(m) = wid; lRef(m) = len; cpRef(m) = cp;
            sprRef(m) = false; hexRef(m) = false; finRef(m) = fin;
            m.cacheKey = key;
            getPositions(m, a0 * (MathF.PI / 180f), a1 * (MathF.PI / 180f), wid, len, cp);
            m.GenerateMesh();
            return FloorMesh.cache.ContainsKey(key);
        }

        private struct KeyVals : IEquatable<KeyVals>
        {
            private readonly int a, b, c, d, e;
            public KeyVals(float a0, float a1, float w, float l, int cp) { a = BitConverter.SingleToInt32Bits(a0); b = BitConverter.SingleToInt32Bits(a1); c = BitConverter.SingleToInt32Bits(w); d = BitConverter.SingleToInt32Bits(l); e = cp; }
            public bool Equals(KeyVals o) => a == o.a && b == o.b && c == o.c && d == o.d && e == o.e;
            public override bool Equals(object o) => o is KeyVals k && Equals(k);
            public override int GetHashCode() { unchecked { int h = a; h = h * 397 ^ b; h = h * 397 ^ c; h = h * 397 ^ d; return h * 397 ^ e; } }
        }
        private static readonly Dictionary<KeyVals, string> keyMemo = new Dictionary<KeyVals, string>();
        private static System.Globalization.CultureInfo keyCulture;

        private static FloorMesh Scratch()
        {
            if (scratch != null) return scratch;
            go = new GameObject("StutterFix.MeshWarm") { hideFlags = HideFlags.HideAndDontSave };
            go.SetActive(false);
            scratch = go.AddComponent<FloorMesh>();
            FloorMesh.floorMeshesThatNeedUpdate.Remove(scratch);
            return scratch;
        }

        internal static void Release()
        {
            try { if (scratch != null) FloorMesh.floorMeshesThatNeedUpdate.Remove(scratch); if (go != null) UnityEngine.Object.Destroy(go); } catch { }
            go = null; scratch = null; lastFloors = null;
        }
    }
}
