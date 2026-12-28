using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;

namespace StutterFix
{
    // 글꼴에 새 글자를 더할 때의 합자·자간·발음 기호 조회 (2026-12-21)
    //   TextMeshPro 는 새 글자마다 글꼴 파일의 표에서 그 글자로 시작하는 기록을 찾는다. 엔진은 마지막에 본 글꼴 하나의 표만 들고 있어서,
    //   여러 글꼴(한글·영문·대체 글꼴)이 번갈아 글자를 더하면 바뀔 때마다 표를 처음부터 다시 푼다(본고딕 45ms, 다른 글꼴 1~9ms).
    //   맵을 처음 열 때 모두 1~1.8초, 곡 중 처음 보는 글자가 나오면 한 프레임에 75~150ms.
    //   글꼴마다 기록 전체를 한 번만 받아 앞 글자별로 찾아 쓴다. 받은 기록은 게임(TMP)의 더하기 함수에 그대로 넘긴다.
    internal static class FontFeat
    {
        internal static bool Enabled = true, Verify;
        internal static long Served, Fonts, Checked, Wrong, Passed; internal static double LoadMs, PassMs, PassMax, RestMs;
        private static object small; private static bool smallKern; private static int smallCount; private static long passT0;
        private static Type handleType; private static MethodInfo addLig, addPair, addBase, addMark, load;
        private static MethodInfo[] all, one; private static FieldInfo face, added; private static MethodInfo kernOf; private static FieldInfo[] first; private static FieldInfo faceId, faceIndex;
        private static readonly Dictionary<KeyValuePair<long, int>, Table[]> fonts = new Dictionary<KeyValuePair<long, int>, Table[]>();
        private static readonly string[] kinds = { "LigatureSubstitution", "PairAdjustment", "MarkToBaseAdjustment", "MarkToMarkAdjustment" };
        private static readonly object[] arg1 = new object[1];

        private sealed class Table
        {
            internal Array All; internal int[] Next; internal readonly Dictionary<uint, int> Head = new Dictionary<uint, int>();
            internal Array Slice(uint g)
            {
                if (!Head.TryGetValue(g, out int i)) return null;
                int n = 0; for (int k = i; k >= 0; k = Next[k]) n++;
                var r = Array.CreateInstance(All.GetType().GetElementType(), n); for (int k = 0; i >= 0; i = Next[i]) Array.Copy(All, i, r, k++, 1);
                return r;
            }
            internal bool Any(List<uint> l) { foreach (uint g in l) if (g != 0 && Head.ContainsKey(g)) return true; return false; }
            internal bool Kern;   // 옛 kern 표가 있는 글꼴. 엔진은 물은 글자가 모두 GPOS 에 앞 글자로 없을 때만 kern 표를 본다 → 그때는 원래 코드에 맡긴다.
        }

        private static MethodInfo Find(string name, int args, Type second)
        {
            foreach (var m in typeof(FontEngine).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (m.Name != name) continue; var p = m.GetParameters();
                if (p.Length == args && p[0].ParameterType == handleType && (second == null || p[1].ParameterType == second)) return m;
            }
            throw new MissingMethodException("FontEngine." + name);
        }

        internal static void Install(Harmony h)
        {
            Forget(); const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            handleType = typeof(FontEngine).Assembly.GetType("UnityEngine.TextCore.LowLevel.FontFaceHandle", true);
            faceId = handleType.GetField("fontInstanceID", any); faceIndex = handleType.GetField("faceIndex", any);
            if (faceId == null || faceIndex == null) throw new MissingFieldException("FontFaceHandle");
            all = new MethodInfo[4]; one = new MethodInfo[4]; first = new FieldInfo[4]; var firstNames = new[] { "m_ComponentGlyphIDs", null, "m_BaseGlyphID", "m_BaseMarkGlyphID" };
            for (int i = 0; i < 4; i++)
            {
                all[i] = Find("GetAll" + kinds[i] + "Records", 1, null); one[i] = Find("Get" + kinds[i] + "Records", 2, i == 0 ? typeof(uint) : typeof(List<uint>));
                if (firstNames[i] != null && (first[i] = all[i].ReturnType.GetElementType().GetField(firstNames[i], any)) == null) throw new MissingFieldException(firstNames[i]);
            }
            kernOf = AccessTools.Method(typeof(FontEngine), "PopulatePairAdjustmentRecordMarshallingArray_from_GlyphIndex_FontFaceHandle"); if (kernOf == null) throw new MissingMethodException("FontEngine kern");
            touch = one[0]; small = null; passT0 = 0;
            var t = typeof(TMP_FontAsset); face = t.GetField("m_FontFaceHandle", any); added = t.GetField("m_GlyphIndexListNewlyAdded", any); load = t.GetMethod("LoadFontFace", any, null, Type.EmptyTypes, null);
            addLig = t.GetMethod("AddLigatureSubstitutionRecords", any); addPair = t.GetMethod("AddPairAdjustmentRecords", any); addBase = t.GetMethod("AddMarkToBaseAdjustmentRecords", any); addMark = t.GetMethod("AddMarkToMarkAdjustmentRecords", any);
            var a = t.GetMethod("UpdateGSUBFontFeaturesForNewGlyphIndex", any); var b = t.GetMethod("UpdateGlyphAdjustmentRecords", any, null, Type.EmptyTypes, null); var c = t.GetMethod("UpdateDiacriticalMarkAdjustmentRecords", any, null, Type.EmptyTypes, null);
            if (face == null || added == null || load == null || addLig == null || addPair == null || addBase == null || addMark == null || a == null || b == null || c == null) throw new MissingMethodException("TMP_FontAsset");
            h.Hook(a, prefix: new HarmonyMethod(typeof(FontFeat), nameof(LigPrefix)));
            h.Hook(b, prefix: new HarmonyMethod(typeof(FontFeat), nameof(PairPrefix)), postfix: new HarmonyMethod(typeof(FontFeat), nameof(PairPostfix)));
            h.Hook(c, prefix: new HarmonyMethod(typeof(FontFeat), nameof(MarkPrefix)));
            Lg.I("[글꼴] 새 글자의 합자·자간 표는 글꼴마다 한 번만 읽음");
        }
        internal static void Forget() { fonts.Clear(); }

        private static Table[] Get(TMP_FontAsset f)
        {
            object h = face.GetValue(f); long id = (long)faceId.GetValue(h); if (id == 0) return null;
            var key = new KeyValuePair<long, int>(id, (int)faceIndex.GetValue(h));
            if (fonts.TryGetValue(key, out var t)) return t;
            long t0 = Stopwatch.GetTimestamp(); int n = 0;
            try
            {
                t = new Table[4]; arg1[0] = h;
                for (int k = 0; k < 4; k++)
                {
                    var x = t[k] = new Table(); x.All = (Array)all[k].Invoke(null, arg1); if (x.All == null) continue;
                    x.Next = new int[x.All.Length]; n += x.All.Length; var pairs = x.All as GlyphPairAdjustmentRecord[];
                    for (int i = x.All.Length - 1; i >= 0; i--)
                    {
                        uint g;
                        if (pairs != null) g = pairs[i].firstAdjustmentRecord.glyphIndex;
                        else { object v = first[k].GetValue(x.All.GetValue(i)); if (v is uint u) g = u; else { var c = v as uint[]; if (c == null || c.Length == 0) continue; g = c[0]; } }
                        x.Next[i] = x.Head.TryGetValue(g, out int o) ? o : -1; x.Head[g] = i;
                    }
                }
                // 표가 없으면 8(못 찾음)을 돌려준다. 없는 글자를 물어 엔진 쪽 결과 목록에 아무것도 남기지 않는다.
                t[1].Kern = Convert.ToInt32(kernOf.Invoke(null, new object[] { h, 65535u, 0 })) != 8;
            }
            catch (Exception e) { t = null; Lg.I("[글꼴] " + f.name + " 표를 한 번에 읽지 못해 원래대로 함: " + e); }
            finally { arg1[0] = null; }
            fonts[key] = t; Rest(h, t, n); double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; LoadMs += ms; Fonts++;
            if (Edition.Dev || ms > 5) Lg.I("[글꼴] " + (f.sourceFontFile != null ? f.faceInfo.familyName + " " + f.faceInfo.styleName : f.name) + " 합자·자간 " + n + "개 읽음 " + ms.ToString("F1") + "ms");
            return t;
        }
        // 엔진은 다른 글꼴을 물을 때 들고 있던 표를 버리는데, 본고딕은 버리는 데만 약 39ms 다. 그대로 두면 곡 시작 뒤 kern 글꼴을 물을 때 그 값을 낸다.
        // 큰 표를 읽은 직후(곡 밖) 작은 글꼴을 한 번 물어 그 자리에서 버리게 한다. 곡 중에 묻게 되는 kern 글꼴이 있으면 그 글꼴을 남긴다.
        private static void Rest(object h, Table[] t, int n)
        {
            if (t == null) return; bool kern = t[1].Kern;
            if (small == null || kern && !smallKern || kern == smallKern && n < smallCount) { small = h; smallKern = kern; smallCount = n; }
            if (n < 5000 || Hitch.Playing || ReferenceEquals(small, h)) return;
            long t0 = Stopwatch.GetTimestamp(); kernTouch[0] = small; kernTouch[1] = 65535u; touch.Invoke(null, kernTouch); RestMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
        private static readonly object[] kernTouch = new object[2]; private static MethodInfo touch;   // 합자를 하나 묻는다(없는 글자)
        public static void PairPostfix()
        {
            if (passT0 == 0) return; double ms = (Stopwatch.GetTimestamp() - passT0) * 1000.0 / Stopwatch.Frequency; passT0 = 0; Passed++; PassMs += ms; if (ms > PassMax) PassMax = ms;
        }
        private static void Add(TMP_FontAsset f, Table t, uint g, MethodInfo m)
        {
            var s = t.Slice(g); if (s == null) return; arg1[0] = s; try { m.Invoke(f, arg1); } finally { arg1[0] = null; }
        }
        public static bool LigPrefix(TMP_FontAsset __instance, uint glyphIndex)
        {
            if (!Enabled) return true; var t = Get(__instance); if (t == null) return true;
            if (Verify) Compare(__instance, t, 0, glyphIndex); Add(__instance, t[0], glyphIndex, addLig); Served++; return false;
        }
        public static bool PairPrefix(TMP_FontAsset __instance) { return Many(__instance, 1, addPair); }
        public static bool MarkPrefix(TMP_FontAsset __instance)
        {
            if (!Enabled || Get(__instance) == null) return true; Many(__instance, 2, addBase); Many(__instance, 3, addMark); return false;
        }
        private static bool Many(TMP_FontAsset f, int k, MethodInfo m)
        {
            if (!Enabled) return true; var l = added.GetValue(f) as List<uint>; if (l == null) return true; var t = Get(f); if (t == null) return true;
            if (Verify && l.Count > 0) CompareList(f, t, k, l);
            if (k == 1 && t[1].Kern && !t[1].Any(l)) { if (l.Count > 0) passT0 = Stopwatch.GetTimestamp(); return true; }
            foreach (uint g in l) { if (g == 0) break; Add(f, t[k], g, m); Served++; }
            return false;
        }
        // 지금 떠 있는 글꼴 가운데 이미 글자를 더한 적이 있는 것은 미리 읽는다(곡 중 처음 보는 글자가 나와도 표를 읽느라 멈추지 않게).
        // 글꼴은 게임 것이라 맵이 바뀌어도 그대로다. 편집기 안에서 다시 열 때는 메모리에 앞 맵의 오브젝트가 많아 찾기만 137ms(Arche)라 장면마다 한 번만.
        internal static bool WarmOnce = true; private static int warmedFor;
        internal static void Warm()
        {
            if (!Enabled || load == null) return; int n = 0; long t0 = Stopwatch.GetTimestamp();
            var game = scnGame.instance; int id = game ? game.GetInstanceID() : 0;
            if (WarmOnce && id != 0 && id == warmedFor && fonts.Count > 0) return;
            warmedFor = id;
            foreach (var f in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
            {
                if (f == null || f.atlasPopulationMode != AtlasPopulationMode.Dynamic || f.sourceFontFile == null || f.glyphTable == null || f.glyphTable.Count == 0) continue;
                if (Convert.ToInt32(load.Invoke(f, null)) != 0) continue; long was = Fonts; Get(f); if (Fonts != was) n++;
            }
            if (n > 0) Lg.I("[글꼴] 미리 읽은 글꼴 " + n + "개 " + ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency).ToString("F1") + "ms");
        }

        // ── 대조: 엔진에 글자 하나로 물은 것과 게임이 실제로 쓰는 값이 같은지 ──
        private static void Compare(TMP_FontAsset f, Table[] t, int k, uint g)
        {
            var real = (Array)one[k].Invoke(null, new object[] { face.GetValue(f), k == 0 ? (object)g : new List<uint> { g } });
            string a = Text(real, k), b = Text(t[k].Slice(g), k); if (k == 1 && t[1].Kern && b == "") return; Checked++;
            if (a != b && Wrong++ < 20) Lg.I("[글꼴] 다름 " + f.name + " " + kinds[k] + " 글자 " + g + ": 엔진 [" + Cut(a) + "] 모드 [" + Cut(b) + "]");
        }
        private static string Group(string s)
        {
            var d = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in s.Split('|')) { if (r == "") continue; string key = r.Substring(0, r.IndexOfAny(new[] { '/', ' ' })); d.TryGetValue(key, out var o); d[key] = o + r + "|"; }
            return string.Concat(d.Values);
        }
        private static void CompareList(TMP_FontAsset f, Table[] t, int k, List<uint> l)
        {
            string a = Text((Array)one[k].Invoke(null, new object[] { face.GetValue(f), l }), k), b = ""; if (k == 1 && t[1].Kern && !t[1].Any(l)) return;
            { var done = new HashSet<uint>(); foreach (uint g in l) if (done.Add(g)) b += Text(t[k].Slice(g), k); a = Group(a); b = Group(b); }
            Checked++; if (a != b && Wrong++ < 20) Lg.I("[글꼴] 묶음 다름 " + f.name + " " + kinds[k] + " 글자 " + string.Join(",", l) + ": 엔진 " + a.Length + " [" + Cut(a) + "] 모드 " + b.Length + " [" + Cut(b) + "]");
        }
        private static string Cut(string s) { return s.Length > 160 ? s.Substring(0, 160) : s; }
        private static string Text(Array x, int k)
        {
            var sb = new StringBuilder(); if (x == null) return "";
            if (x is GlyphPairAdjustmentRecord[] p)
            {
                foreach (var r in p)
                {
                    var a = r.firstAdjustmentRecord; var b = r.secondAdjustmentRecord; if (a.glyphIndex == 0 && b.glyphIndex == 0) break; var v = a.glyphValueRecord; var w = b.glyphValueRecord;
                    sb.Append(a.glyphIndex).Append('/').Append(b.glyphIndex).Append(' ').Append(v.xPlacement).Append(',').Append(v.yPlacement).Append(',').Append(v.xAdvance).Append(',').Append(v.yAdvance).Append(' ').Append(w.xPlacement).Append(',').Append(w.yPlacement).Append(',').Append(w.xAdvance).Append(',').Append(w.yAdvance).Append('|');
                }
                return sb.ToString();
            }
            var fs = x.GetType().GetElementType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            foreach (var r in x)
            {
                if (k == 0 ? fs[0].GetValue(r) == null || (uint)fs[1].GetValue(r) == 0 : (uint)fs[0].GetValue(r) == 0 || (uint)fs[2].GetValue(r) == 0) break;
                foreach (var q in fs)
                {
                    object v = q.GetValue(r);
                    if (v is uint[] u) sb.Append(string.Join("+", Array.ConvertAll(u, z => z.ToString())));
                    else if (v is uint) sb.Append(v);
                    else foreach (var w in v.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) sb.Append(((float)w.GetValue(v)).ToString("R")).Append(',');
                    sb.Append(' ');
                }
                sb.Append('|');
            }
            return sb.ToString();
        }
#if AUTOTEST
        // 떠 있는 모든 동적 글꼴의 글자 1~limit 를 하나씩 물어 전부 같은지
        internal static string TestAll(int limit)
        {
            int n = 0; Checked = Wrong = 0;
            foreach (var f in Resources.FindObjectsOfTypeAll<TMP_FontAsset>())
            {
                if (f == null || f.atlasPopulationMode != AtlasPopulationMode.Dynamic || f.sourceFontFile == null || Convert.ToInt32(load.Invoke(f, null)) != 0) continue;
                var t = Get(f); if (t == null) continue; n++;
                for (int k = 0; k < 4; k++)
                {
                    for (uint g = 1; g <= limit; g++) Compare(f, t, k, g);
                    foreach (uint g in new List<uint>(t[k].Head.Keys)) if (g > limit) Compare(f, t, k, g);
                }
                var rnd = new System.Random(11);
                for (int k = 1; k < 4; k++)
                {
                    var keys = new List<uint>(t[k].Head.Keys);
                    for (int i = 0; i < 400; i++)
                    {
                        var l = new List<uint>(); int size = new[] { 1, 2, 5, 30 }[i % 4];
                        while (l.Count < size)
                        {
                            uint g = rnd.Next(3) == 0 && keys.Count > 0 && i % 8 < 4 ? keys[rnd.Next(keys.Count)] : rnd.Next(2) == 0 && f.glyphTable.Count > 0 ? f.glyphTable[rnd.Next(f.glyphTable.Count)].index : (uint)rnd.Next(1, i % 3 == 0 ? 200 : 3000);
                            if (i % 8 >= 4 && t[k].Head.ContainsKey(g)) { g = (uint)rnd.Next(1, 3000); if (t[k].Head.ContainsKey(g)) continue; }
                            if (g != 0 && !l.Contains(g)) l.Add(g);
                        }
                        CompareList(f, t, k, l);
                    }
                }
            }
            return "글꼴 " + n + "개, 대조 " + Checked + "번, 다름 " + Wrong + ", 표 읽기 모두 " + LoadMs.ToString("F0") + "ms (" + Fonts + "개)";
        }
#endif
    }
}
