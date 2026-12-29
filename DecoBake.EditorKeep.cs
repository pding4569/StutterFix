#if AUTOTEST || GPUDECO
using System;
using System.Collections.Generic;
using ADOFAI;
using UnityEngine;

namespace StutterFix
{
    // 편집기에서 아무것도 고치지 않고 다시 재생할 때, 지난 재생이 모은 장식·효과 표를 그대로 쓴다 (2026-12-29).
    // 편집기는 무엇이 바뀌었는지 몰라 재생할 때마다 장식 전부와 효과 전부를 다시 모으고 표를 다시 구웠다(Arche 재생마다 약 0.45초).
    // 표를 만드는 데 쓰는 것을 빠짐없이 견줘 모두 같을 때만 쓴다. 하나라도 다르면 원래대로 전부 다시 모은다.
    //   장식: 객체 목록이 같음(TryReusePlayerPreparation) + 장식 이벤트 전체의 지문·이미지 목록이 같음(EditorDecoSig) + 처음 상태 기록이 그대로(RefreshEdited 가
    //     하나라도 새로 적으면 표를 버린다) + 히트박스·조건 연결 같음
    //   효과(장식 이동, 장식을 바꿀 수 있는 다른 효과만. 나머지는 표에 쓰이지 않는다): 타일마다 같은 객체·같은 순서 + 예약 순서가 같음 + 시작 시각·밀기·각도·조건 표시가 같음
    //     + 그사이 장식 이동 효과의 값을 새로 푼 적이 없음(FfxReuse 가 이벤트의 값 사전이 그대로일 때만 풀어 둔 값을 남긴다)
    //   그 밖: 타일 시각, 음높이, 이징 기본값, 화질 (PlayerPrepFingerprint)
    internal static partial class DecoBake
    {
        internal static bool EditorReuse = true;
        internal static int EditorReused; internal static string EditorWhy = "";
        private sealed class EditorSnap
        {
            internal long Deco; internal int Fresh;
            internal ffxPlusBase[] Tiles;   // 타일 순서로, 장식 이동 효과와 장식을 바꿀 수 있는 다른 효과만
            internal ffxMoveDecorationsPlus[] Order;                // 예약 순서로, 장식 이동 효과만
            internal int Writers;                                  // 예약 안의, 장식을 바꿀 수 있는 다른 효과 수
            internal double[] Start, Shift; internal float[] Degree; internal byte[] Flags;
            internal byte[] Links;
        }
        private static EditorSnap editorSnap;

        // 필터처럼 재생마다 새로 만드는 효과는 표와 상관없어 건너뛴다. 이름으로 가리는 것은 종류마다 한 번만 한다
        private static readonly Dictionary<Type, byte> effectKind = new Dictionary<Type, byte>();
        private static byte KindOf(ffxPlusBase f)
        {
            if (f is ffxMoveDecorationsPlus) return 1;
            var t = f.GetType();
            if (!effectKind.TryGetValue(t, out byte k)) effectKind[t] = k = (byte)(UnknownWriter(f) ? 2 : 0);
            return k;
        }
        private static byte FlagsOf(ffxPlusBase f)
        {
            int v = (f.runManually ? 1 : 0) | (f.runOnHit ? 2 : 0);
            var c = f.conditionalInfo;
            if (c != null) for (int i = 0; i < c.Length; i++) if (c[i]) { v |= 4; break; }
            return (byte)v;
        }
        private static byte DecoFlags(scrDecoration d) => (byte)((d.hitboxEvents.Count != 0 ? 1 : 0) | (d.hasConditionalChange ? 2 : 0) | (d.useHitbox ? 4 : 0) | (d.parallax != null && d.parallax.clampToScreen ? 8 : 0));

        private static void CaptureEditor(List<scrFloor> floors, long decoSig)
        {
            editorSnap = null;
            if (!EditorReuse || !scnEditor.instance || prepEffectSnapshot == null || baselineObjects == null) return;
            var s = new EditorSnap { Deco = decoSig, Fresh = FfxReuse.MoveDecoFresh };
            var tiles = new List<ffxPlusBase>();
            for (int i = 0; i < floors.Count; i++) { var list = floors[i].plusEffects; for (int k = 0; k < list.Count; k++) if (KindOf(list[k]) != 0) tiles.Add(list[k]); }
            s.Tiles = tiles.ToArray();
            var order = new List<ffxMoveDecorationsPlus>();
            foreach (var f in prepEffectSnapshot) { int k = KindOf(f); if (k == 1) order.Add((ffxMoveDecorationsPlus)f); else if (k == 2) s.Writers++; }
            s.Order = order.ToArray(); int m = s.Order.Length;
            s.Start = new double[m]; s.Shift = new double[m]; s.Degree = new float[m]; s.Flags = new byte[m];
            for (int i = 0; i < m; i++) { var f = s.Order[i]; s.Start[i] = f.startTime; s.Shift[i] = f.startEffectOffset; s.Degree[i] = f.degreeOffset; s.Flags[i] = FlagsOf(f); }
            var objects = baselineObjects; s.Links = new byte[objects.Length];
            for (int i = 0; i < s.Links.Length; i++) s.Links[i] = DecoFlags(objects[i]);
            editorSnap = s;
        }

        // 지난 재생과 다른 첫 항목의 이름. 모두 같으면 null
        private static string EditorDifference(List<scrFloor> floors, long decoSig)
        {
            var s = editorSnap;
            if (!EditorReuse || s == null) return "기록 없음";
            if (s.Deco != decoSig) return "장식 이벤트나 이미지";
            if (s.Fresh != FfxReuse.MoveDecoFresh) return "장식 이동 값";
            int n = 0; var tiles = s.Tiles;
            for (int i = 0; i < floors.Count; i++)
            {
                var list = floors[i].plusEffects; int c = list.Count;
                for (int k = 0; k < c; k++) { var f = list[k]; if (KindOf(f) != 0 && (n >= tiles.Length || !ReferenceEquals(f, tiles[n++]))) return "타일의 장식 효과"; }
            }
            if (n != tiles.Length) return "타일의 장식 효과 수";
            var now = scrVfxPlus.instance.effects; int o = 0, writers = 0; var order = s.Order;
            for (int i = 0; i < now.Count; i++)
            {
                int kind = KindOf(now[i]);
                if (kind == 0) continue;
                if (kind == 2) { writers++; continue; }
                var f = (ffxMoveDecorationsPlus)now[i];
                if (o >= order.Length || !ReferenceEquals(f, order[o])) return "효과 순서";
                if (BitConverter.DoubleToInt64Bits(s.Start[o]) != BitConverter.DoubleToInt64Bits(f.startTime) || BitConverter.DoubleToInt64Bits(s.Shift[o]) != BitConverter.DoubleToInt64Bits(f.startEffectOffset)
                    || BitConverter.SingleToInt32Bits(s.Degree[o]) != BitConverter.SingleToInt32Bits(f.degreeOffset)) return "효과 시각";
                if (s.Flags[o] != FlagsOf(f)) return "효과 조건";
                o++;
            }
            if (o != order.Length || writers != s.Writers) return "효과 수";
            var objects = baselineObjects;
            for (int i = 0; i < s.Links.Length; i++) if (s.Links[i] != DecoFlags(objects[i])) return "장식 연결";
            return null;
        }
    }
}
#endif
