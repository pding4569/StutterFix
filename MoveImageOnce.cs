using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // scnGame.UpdateDecorationObjects 의 장식 이동 이벤트 훑기(이미지 이름이 있는 MoveDecorations 마다
    // Path.Combine(Path.GetDirectoryName(levelPath), 이름) 뒤 imgHolder.GetOrAddSprite)가 같은 이미지를 수만 번 다시 묻는다.
    // DD 맵 열기: GetDirectoryName 180ms + Combine 100ms + GetOrAddSprite 의 파일 시각 확인 114ms (2026-12-22 프로파일).
    // - GetDirectoryName/Combine 은 입력만으로 정해지는 문자열 함수라 같은 입력이면 지난 결과를 돌려준다.
    // - 같은 프레임 안에서 같은 (이름, 경로)로 이미 성공한 GetOrAddSprite 는, 사전에 같은 스프라이트 객체가 그대로 있으면
    //   원래 함수가 하는 일(파일 시각 비교 -> 같음 -> inUse = true, 성공, 그 스프라이트)을 그대로 하고 돌아간다.
    //   파일 시각은 LoadFix 가 프레임마다 기억하므로(CacheFileTimes) 원래 함수도 같은 시각을 받는다. 그 조건이 아니거나
    //   GetOrAddSprite 에 StutterFix 밖의 패치가 있으면 이 호출 동안 매번 원래 함수를 부른다.
    internal static class MoveImageOnce
    {
        internal static bool Enabled = true;
        internal static int Sites, Calls, Skipped, ScopesOff;
#if AUTOTEST
        internal static bool Verify = false; internal static int VerifyChecked, VerifyDiff;
#endif
        static readonly MethodInfo dirM = AccessTools.Method(typeof(Path), nameof(Path.GetDirectoryName), new[] { typeof(string) });
        static readonly MethodInfo combineM = AccessTools.Method(typeof(Path), nameof(Path.Combine), new[] { typeof(string), typeof(string) });
        static readonly MethodInfo getM = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.GetOrAddSprite),
            new[] { typeof(string), typeof(string), typeof(LoadResult).MakeByRefType() });

        struct Rec { internal string Path; internal TextureManager Tm; internal TextureManager.CustomSprite Sprite; internal int Frame; }
        static bool scope; static int depth;
        static readonly Dictionary<string, Rec> seen = new Dictionary<string, Rec>(StringComparer.Ordinal);
        static string dirIn, dirOut; static readonly Dictionary<string, string> combined = new Dictionary<string, string>(StringComparer.Ordinal);
        static string combineDir;

        internal static void Install(Harmony h)
        {
            if (!Enabled || dirM == null || combineM == null || getM == null) return;
            var m = AccessTools.Method(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) });
            if (m == null) return;
            Sites = 0;
            h.Patch(m, prefix: new HarmonyMethod(typeof(MoveImageOnce), nameof(Begin)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(MoveImageOnce), nameof(End)) { priority = Priority.Last },
                transpiler: new HarmonyMethod(typeof(MoveImageOnce), nameof(Transpiler)));
            Lg.I("[로딩] 장식 이동 이미지 같은 이름 다시 묻지 않기 설치 (바꾼 곳 " + Sites + ")");
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = new List<CodeInstruction>(code);
            foreach (var c in list)
            {
                if (c.Calls(dirM)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(MoveImageOnce), nameof(Dir)); Sites++; }
                else if (c.Calls(combineM)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(MoveImageOnce), nameof(Combine)); Sites++; }
                else if (c.Calls(getM)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(MoveImageOnce), nameof(Get)); Sites++; }
            }
            return list;
        }

        static bool ForeignOnGet()
        {
            var info = Harmony.GetPatchInfo(getM);
            return info != null && info.Owners.Any(o => !o.StartsWith("StutterFix", StringComparison.Ordinal));
        }

        public static void Begin()
        {
            if (depth++ > 0) return;
            seen.Clear(); combined.Clear(); combineDir = null; dirIn = dirOut = null;
            scope = LoadFix.CacheFileTimes && !ForeignOnGet();
            if (!scope) ScopesOff++;
        }
        public static Exception End(Exception __exception)
        {
            if (--depth <= 0) { depth = 0; scope = false; seen.Clear(); combined.Clear(); combineDir = null; dirIn = dirOut = null; }
            return __exception;
        }

        public static string Dir(string path)
        {
            if (path != null && dirIn != null && (ReferenceEquals(path, dirIn) || string.Equals(path, dirIn, StringComparison.Ordinal))) return dirOut;
            var r = Path.GetDirectoryName(path);   // 예외(잘못된 경로)도 원래대로
            dirIn = path; dirOut = r;
            return r;
        }

        public static string Combine(string a, string b)
        {
            if (a == null || b == null) return Path.Combine(a, b);   // 원래 예외 그대로
            if (!string.Equals(a, combineDir, StringComparison.Ordinal)) { combined.Clear(); combineDir = a; }
            if (combined.TryGetValue(b, out var r)) return r;
            r = Path.Combine(a, b);
            combined[b] = r;
            return r;
        }

        public static TextureManager.CustomSprite Get(TextureManager tm, string key, string filePath, out LoadResult status)
        {
            if (tm == null) throw new NullReferenceException();
            Calls++;
            if (scope && key != null && filePath != null && seen.TryGetValue(key, out var rec) && ReferenceEquals(rec.Tm, tm)
                && rec.Frame == Time.frameCount && string.Equals(rec.Path, filePath, StringComparison.Ordinal)
                && tm.customSprites.TryGetValue(key, out var cur) && ReferenceEquals(cur, rec.Sprite))
            {
#if AUTOTEST
                if (Verify)
                {
                    var o = tm.GetOrAddSprite(key, filePath, out var st);
                    VerifyChecked++;
                    if (!ReferenceEquals(o, cur) || st != LoadResult.Successful) VerifyDiff++;
                }
#endif
                Skipped++;
                cur.inUse = true;
                status = LoadResult.Successful;
                return cur;
            }
            var res = tm.GetOrAddSprite(key, filePath, out status);
            if (scope && key != null && filePath != null && status == LoadResult.Successful && res != null)
                seen[key] = new Rec { Path = filePath, Tm = tm, Sprite = res, Frame = Time.frameCount };
            return res;
        }
    }
}
