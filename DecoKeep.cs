using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using ADOFAI;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace StutterFix
{
    // 장식 되돌리기에서 지난 되돌리기 그대로인 장식은 건너뛰기 (2026-12-29).
    //
    // 게임은 편집기에서 재생을 누를 때와 정지할 때마다 모든 장식을 처음부터 다시 설정한다. 정지 직후에 이미 했고 편집 화면에서 아무도 건드리지 않았으면
    // 재생 때의 것은 이미 있는 값을 다시 쓰는 일이다: 12개 맵에서 재보니 정지 -> 재생 사이에 달라진 장식은 하나도 없었다(Arche 28,835개에 0.24초).
    // 정지할 때도 짧게 재생했으면 대부분 클릭용 상자만 꺼져 있다.
    //
    // 되돌리기가 끝날 때마다 그림 장식의 스크립트 객체 전체, 시차 객체, 두 변환, 그리기 순서·켜짐·그림·색·재질을 찍어 두고(native/sfnative/decokeep.cpp)
    // 다음 되돌리기에서 지금 것과 비트까지 비교한다. 같으면 되돌리기가 쓸 값이 이미 다 들어 있다. 객체 밖에 있는 입력은 여기서 본다:
    // 붙은 타일의 자리, 이미지 파일(이름마다 한 번), 카메라(다르면 자리만 다시 계산), 이벤트 데이터(Light 가 먼저 확인).
    // 여러 장식이 함께 쓰는 태그 목록은 비우고 다시 만드므로 원래와 같은 차례로 넣는다. 블렌드·마스크를 쓰는 장식과 글자·모양 장식은 원래 하던 가벼운 길로 간다.
    internal static unsafe partial class ExitFix
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_keep_decos(long* list, byte* store, int stride, int n, int* o, byte* mark, int mode, int* why);
        internal static bool KeepOn = true; internal static long KeptAll, KeptMoved, KeptBox, KeptTile; internal static string KeepWhy = "", keepLook = "", keepTile = "";
        private static int keepState, keepStride, keepRows, keepCount; private static int[] keepAt; private static byte* keepStore; private static byte[] keepMark = new byte[0]; private static bool keepReady, keepNow, keepStill; private static long keepType;
        private static readonly int[] keepMiss = new int[8], keepNo = new int[6], keepOut = new int[5];   // keepNo: 찍지 않은 까닭(종류, 블렌드, 마스크, 형식, 행성·타일 따라감, 타일)
        private static readonly AccessTools.FieldRef<List<scrDecoration>, scrDecoration[]> decoItems = AccessTools.FieldRefAccess<List<scrDecoration>, scrDecoration[]>("_items");
        // 자리마다: 태그 번호(-1: "NO TAG" 만, -2 아래: 여러 개), 이미지 번호(-1: 이 길로 못 감), 붙은 타일 번호
        private static int[] keepAim = new int[0], aimed = new int[0]; private static byte[] keepMask = new byte[0];   // 마스크 대상 태그 번호(-1 없음), 태그마다 알린 데까지, 마스크 종류
        private static int[] keepTag = new int[0], keepImage = new int[0], keepFloor = new int[0];
        private static readonly Dictionary<string, int> tagIds = new Dictionary<string, int>(), imageIds = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly List<string> tagNames = new List<string>(), imageNames = new List<string>(); private static readonly List<int> tagSizes = new List<int>(); private static readonly List<int[]> tagSets = new List<int[]>();
        private static readonly List<TextureManager.CustomSprite> imageSprites = new List<TextureManager.CustomSprite>();
        private static List<scrDecoration>[] tagLists = new List<scrDecoration>[0]; private static byte[] imageState = new byte[0];   // 이번 되돌리기에서: 0 아직, 1 그대로, 2 다름
        private static scrFloor[] floorSeen = new scrFloor[0]; private static Vector3[] floorAt = new Vector3[0]; private static byte[] floorUse = new byte[0]; private static int floorCount;   // 쓰임: 0 안 씀, 1 씀, 2 옮겨짐, 3 다른 타일
        private struct Eye { public Vector3 At; public Quaternion Turn; public float Size, Zoom, Tile; public Rect Pixels; public int W, H, Old; public long Red, Blue, Green; }
        private static Eye keepEye;

        private static int FieldAt(Type t, string name) { var f = AccessTools.Field(t, name); if (f == null) throw new MissingFieldException(t.Name + "." + name); return UnsafeUtility.GetFieldOffset(f); }
        private static int ObjectSize(Type t)
        {
            int end = 16; for (var b = t; b != null && b != typeof(object); b = b.BaseType) foreach (var f in b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                end = Math.Max(end, UnsafeUtility.GetFieldOffset(f) + (f.FieldType.IsValueType ? UnsafeUtility.SizeOf(f.FieldType) : 8));
            return (end + 7) & ~7;
        }
        private static bool KeepLearn()
        {
            keepState = -1;
            try
            {
                if (!SfNative.Ready || !SfNative.KeepReady || !EngineRead.Ok || !EngineRead.SpriteOk || !EngineRead.MoreOk || !EngineRead.LocalOk || !EngineRead.CamOk || !EngineRead.ListOk
                    || !EngineRead.MatchAt(0x6AECA, new byte[] { 0x8B, 0x99, 0xE8, 0x01, 0x00, 0x00 }) || !EngineRead.MatchAt(0xBE780, new byte[] { 0x0F, 0xB6, 0x41, 0x46, 0xC3 })) throw new InvalidOperationException("엔진 모양");
                Type d = typeof(scrDecoration), v = typeof(scrVisualDecoration), p = typeof(scrParallax); int size = ObjectSize(v), par = ObjectSize(p);
                if (AccessTools.Field(p, "endPosition").FieldType != typeof(Vector2) || size > 4096 || par > 1024) throw new InvalidOperationException("크기 " + size + " " + par);
                keepAt = new[] { FieldAt(typeof(UnityEngine.Object), "m_CachedPtr"), size, par, FieldAt(p, "endPosition"), FieldAt(d, "parallax"), FieldAt(d, "pivotTrans"), FieldAt(d, "childTransform"), FieldAt(v, "spriteRenderer"), FieldAt(d, "editorCollider"), FieldAt(d, "selectionBordersObject") };
                keepStride = (16 + ((size + 15) & ~15) + ((par + 15) & ~15) + 144 + 64 + 63) & ~63; keepState = 1; Lg.I("[장식 그대로] 준비됨: 객체 " + size + "+" + par + ", 한 줄 " + keepStride); return true;
            }
            catch (Exception ex) { KeepWhy = ex.Message; Lg.I("[장식 그대로] 안 씀: " + ex.Message); return false; }
        }
        internal static void KeepForget()
        {
            keepReady = keepNow = false; keepCount = keepRows = floorCount = 0; if (keepStore != null) { UnsafeUtility.Free(keepStore, Unity.Collections.Allocator.Persistent); keepStore = null; }
            tagIds.Clear(); tagNames.Clear(); tagSizes.Clear(); tagSets.Clear(); imageIds.Clear(); imageNames.Clear(); imageSprites.Clear(); tagLists = new List<scrDecoration>[0]; floorSeen = new scrFloor[0]; floorAt = new Vector3[0]; floorUse = new byte[0];
        }

        private static bool SeeEye(out Eye e)
        {
            e = default(Eye); var c = ADOBase.controller; var g = ADOBase.customLevel; if (c == null || c.camy == null || c.camy.camobj == null || !g || g.levelData == null) return false;
            var t = c.camy.transform; var cam = c.camy.camobj; e.At = t.position; e.Turn = t.rotation; e.Size = cam.orthographicSize; e.Pixels = cam.pixelRect; e.Zoom = g.levelData.camZoom; e.Tile = c.tileSize; e.W = Screen.width; e.H = Screen.height; e.Old = c.disableV15Features ? 1 : 0; e.Red = Id(c.planetRed); e.Blue = Id(c.planetBlue); e.Green = Id(c.planetGreen); return true;
        }
        private static long Id(UnityEngine.Object o) { return (object)o == null ? 0 : EngineRead.Ptr(o); }
        private static bool SameEye(ref Eye a, ref Eye b) { fixed (Eye* x = &a) fixed (Eye* y = &b) return UnsafeUtility.MemCmp(x, y, sizeof(Eye)) == 0; }

        // 되돌리기를 시작할 때. 무엇이 그대로인지 알아 둔다
        private static void KeepBegin(List<scrDecoration> all, List<scrFloor> floors)
        {
            bool ready = keepReady; keepNow = keepReady = false;   // 다시 찍을 때까지는 아무것도 믿지 않는다
            if (!KeepOn || !ready || keepState != 2 || all.Count != keepCount || keepCount == 0 || floors.Count != floorCount && !stayRun || !SeeEye(out Eye eye)) return;
            if (eye.W != keepEye.W || eye.H != keepEye.H || eye.Tile != keepEye.Tile || eye.Old != keepEye.Old || eye.Red != keepEye.Red || eye.Blue != keepEye.Blue || eye.Green != keepEye.Green) return;   // 화면에 묶인 장식의 자리 계산, 텍스처 반복 끄기, 따라가는 행성이 달라진다
            keepStill = SameEye(ref eye, ref keepEye); keepLook = keepStill ? "" : string.Format("{0}>{1} 돌기 {2}>{3} 크기 {4}>{5} 확대 {6}>{7} 화면 {8}>{9}", keepEye.At, eye.At, keepEye.Turn, eye.Turn, keepEye.Size, eye.Size, keepEye.Zoom, eye.Zoom, keepEye.Pixels, eye.Pixels); Array.Clear(keepMiss, 0, keepMiss.Length); Array.Clear(keepOut, 0, keepOut.Length); int same;
            fixed (byte* m = keepMark) fixed (int* o = keepAt) fixed (int* w = keepMiss) same = sf_keep_decos((long*)(TileRest.Address(decoItems(all)) + 0x20), keepStore, keepStride, keepCount, o, m, 1, w);
            if (same <= 0) return;
            int off = -1; for (int i = 0; i < floorCount; i++) if (floorUse[i] != 0) { var f = i < floors.Count ? floors[i] : null; bool own = (object)f != null && ReferenceEquals(f, floorSeen[i]), ok = own && Same(f.transform.position, floorAt[i]); if (!ok) off = i; floorUse[i] = ok ? (byte)1 : own ? (byte)2 : (byte)3; }
            if (off >= 0) { if (off >= floors.Count) keepTile = off + " 없어짐"; else { var f = floors[off]; var p = f.transform.position; keepTile = off + (ReferenceEquals(f, floorSeen[off]) ? "" : " 다른 객체") + " " + floorAt[off].x.ToString("R") + "," + floorAt[off].y.ToString("R") + ">" + p.x.ToString("R") + "," + p.y.ToString("R"); } }
            if (tagLists.Length < tagNames.Count) { tagLists = new List<scrDecoration>[tagNames.Count + 32]; aimed = new int[tagLists.Length]; } else { Array.Clear(tagLists, 0, tagLists.Length); Array.Clear(aimed, 0, aimed.Length); }
            if (imageState.Length < imageNames.Count) imageState = new byte[imageNames.Count + 64]; else Array.Clear(imageState, 0, imageState.Length);
            keepNow = true;
        }
        // 마스크 대상은 장식이 아니라 옆의 작은 객체에 있다: 되돌리기 밖에서(효과) 불린 장식은 적어 둔다
        private static readonly HashSet<scrDecoration> maskTouched = new HashSet<scrDecoration>();
        private static void MaskTouch(scrVisualDecoration __instance) { if (keepReady) maskTouched.Add(__instance); }
        private static bool Same(Vector3 a, Vector3 b) { return Eq(a.x, b.x) && Eq(a.y, b.y); }   // 게임은 타일의 x, y 만 쓴다(SetPlacementType)

        // 이 장식이 그대로면 태그 목록에만 넣고 true. 아니면 아무것도 하지 않고 false
        private static bool KeepOne(int i, List<scrDecoration> all, scrDecorationManager mgr, string dir, Dictionary<string, TextureManager.CustomSprite> sprites, Dictionary<string, List<scrDecoration>> tagged, bool editor)
        {
            int m = keepMark[i]; if ((m & 3) == 0) return false;
            int image = keepImage[i], masking = keepMask[i] & 127, floor = floorUse[keepFloor[i]]; int no = image < 0 || floor == 3 ? 0 : masking != 0 && ((scrVisualDecoration)all[i]).spriteRenderer.maskInteraction != Interaction((MaskingType)masking) ? 1 : touched.Count != 0 && touched.Contains(all[i]) ? 2 : maskTouched.Count != 0 && maskTouched.Contains(all[i]) ? 3 : -1;
            if (no >= 0) { keepOut[no]++; keepMark[i] = 0; return false; }
            if (imageState[image] != 1 && (imageState[image] == 2 || !KeepPicture(image, (scrVisualDecoration)all[i], mgr, dir, sprites))) { imageState[image] = 2; keepOut[4]++; keepMark[i] = 0; return false; }
            var d = all[i]; int tag = keepTag[i];
            if (tag >= 0) (tagLists[tag] ?? KeepList(tag, tagged)).Add(d);
            else if (tag == -1) { if (!tagged.TryGetValue("NO TAG", out var none)) tagged["NO TAG"] = none = new List<scrDecoration>(); if (stayRun) none.Add(d); }   // 게임은 넣었다가 바로 뺀다: 빈 목록만 남는다(새로 만들 때는 남는다)
            else foreach (int k in tagSets[-2 - tag]) (tagLists[k] ?? KeepList(k, tagged)).Add(d);
            int aim = keepAim[i];   // SetMaskingTarget: 지금까지 그 태그로 들어온 장식들의 마스크 캐시 갱신 알림(집합이라 한 번씩이면 된다)
            if (aim >= 0 && (tagLists[aim] != null || tagged.TryGetValue(tagNames[aim], out tagLists[aim]))) { var l = tagLists[aim]; for (int k = aimed[aim]; k < l.Count; k++) { var sv = l[k] as scrVisualDecoration; if ((object)sv != null) mgr.ForceUpdateAlphaMaskCache(sv); } aimed[aim] = l.Count; }
            if (floor == 2 && keepMask[i] < 128) { d.SetPlacementType(d.placementType); d.SetPosition(d.startPos, d.pivotOffsetVec); keepMark[i] = 3; KeptTile++; }   // 붙은 타일이 옮겨졌다(편집 화면에서만 옮기는 이벤트)
            else if ((m & 3) == 2 || !keepStill) { MoveApply.UpdateNow(d); keepMark[i] = 2; KeptMoved++; } else keepMark[i] = 1;   // 자리만: 찍어 둔 줄은 다시 찍는다
            if (masking != 0) { var v = (scrVisualDecoration)d; v.SetVisible(v.sourceLevelEvent.visible && !v.forceHide); }
            if ((m & 4) != 0 && editor && !BoxLater.Hold) { d.SetCollider(true); KeptBox++; }
            KeptAll++; return true;
        }
        private static List<scrDecoration> KeepList(int tag, Dictionary<string, List<scrDecoration>> tagged)
        {
            string name = tagNames[tag]; if (!tagged.TryGetValue(name, out var l)) tagged[name] = l = new List<scrDecoration>(Math.Max(tagSizes[tag], 4)); return tagLists[tag] = l;
        }
        // 이미지마다 한 번: 파일이 그대로인지, 텍스처 반복 끔, 타일링 갱신 알림 (LightOne 과 같은 일)
        private static bool KeepPicture(int image, scrVisualDecoration v, scrDecorationManager mgr, string dir, Dictionary<string, TextureManager.CustomSprite> sprites)
        {
            string img = imageNames[image]; var ip = FindImagePass(img); var cs = ip?.Cs;
            if (ip == null) { ADOBase.customLevel.imgHolder.GetOrAddSprite(img, System.IO.Path.Combine(dir, img), out _); if (!sprites.TryGetValue(img, out cs) || cs == null) return false; }
            if (!ReferenceEquals(cs, imageSprites[image])) return false;
            var spr = v.spriteRenderer.sprite; if (!(bool)spr) return false;
            if (ip == null) imgPass[img] = ip = new ImgPass { Cs = cs };
            if (!ReferenceEquals(ip.Clamped, spr)) { if (!ADOBase.controller.disableV15Features) spr.texture.wrapMode = TextureWrapMode.Clamp; ip.Clamped = spr; }
            if (!ip.Told) { mgr.UpdateDecorationTiling(img); ip.Told = true; }
            imageState[image] = 1; return true;
        }
        private static void KeepEnd(int kept)
        {
            if (kept == 0) return;
            SpriteAlphaMaskUtils.doRefreshMaskCache = true; var ed = ADOBase.editor; if ((bool)ed) MoveApply.PivotNow(ed.decPivot, true);   // SetPosition 이 장식마다 부르던 것(화면에 하나뿐인 표시라 한 번이면 같다)
        }

        // 되돌리기가 끝난 뒤(Capture): 다시 설정한 장식만 새로 찍는다
        private static bool KeepSkips(int i) { return keepNow && i < keepCount && keepMark[i] != 0; }
        private static void KeepAfter(List<scrDecoration> all)
        {
            bool again = keepNow; keepNow = keepReady = false; maskTouched.Clear();
            if (!KeepOn || keepState < 0 || keepState == 0 && !KeepLearn() || all.Count == 0 || !SeeEye(out keepEye)) return;
            var floors = ADOBase.lm.listFloors; int n = all.Count;
            if (keepRows < n || keepStore == null)
            {
                again = false; if (keepStore != null) UnsafeUtility.Free(keepStore, Unity.Collections.Allocator.Persistent);
                keepRows = n + 64; keepStore = (byte*)UnsafeUtility.Malloc((long)keepStride * keepRows, 64, Unity.Collections.Allocator.Persistent);
                keepMark = new byte[keepRows]; keepTag = new int[keepRows]; keepAim = new int[keepRows]; keepMask = new byte[keepRows]; keepImage = new int[keepRows]; keepFloor = new int[keepRows];
            }
            if (again && floors.Count != floorCount)
            {   // 편집으로 타일 수가 달라졌다(DecoStay.cs): 적어 둔 타일을 새 수에 맞춘다
                int m = floors.Count; if (floorSeen.Length < m) { Array.Resize(ref floorSeen, m + 64); Array.Resize(ref floorAt, m + 64); Array.Resize(ref floorUse, m + 64); }
                int from = Math.Min(m, floorCount); Array.Clear(floorSeen, from, floorSeen.Length - from); Array.Clear(floorUse, from, floorUse.Length - from); floorCount = m;
            }
            if (!again)
            {
                again = false; tagIds.Clear(); tagNames.Clear(); tagSizes.Clear(); tagSets.Clear(); imageIds.Clear(); imageNames.Clear(); imageSprites.Clear();
                floorCount = floors.Count; if (floorSeen.Length < floorCount) { floorSeen = new scrFloor[floorCount]; floorAt = new Vector3[floorCount]; floorUse = new byte[floorCount]; } else { Array.Clear(floorSeen, 0, floorSeen.Length); Array.Clear(floorUse, 0, floorUse.Length); }
                for (int i = 0; i < n; i++) keepMark[i] = 0;
            }
            Array.Clear(keepNo, 0, keepNo.Length); if (scrDecorationManager.instance.taggedDecorations.TryGetValue("NO TAG", out var none) && none.Count != 0 && !stayFresh) return;
            for (int i = 0; i < n; i++)
            {
                int was = keepMark[i]; if (was == 1) { keepMark[i] = 0; continue; }   // 그대로였다
                if (was == 2) continue;                                                // 자리만 옮겼다
                if (was == 3) { ref Base t = ref bases[i]; t.StartPos = t.D.startPos; t.PivotPos = t.D.pivotPosVec; keepMark[i] = 1; KeepFloor(t.FloorNum, t.Floor); continue; }
                keepImage[i] = -1; *(long*)(keepStore + (long)keepStride * i) = 0; ref Base b = ref bases[i]; var v = b.D;
                int no = !b.Ok ? 0 : b.Blend != DecorationBlendMode.None ? 1 : b.MaskTarget == null ? 2 : v.GetType() != typeof(scrVisualDecoration) ? 3 : b.Place == DecPlacementType.RedPlanet || b.Place == DecPlacementType.BluePlanet || b.Place == DecPlacementType.GreenPlanet || v.stickToFloor ? 4
                    : b.FloorNum < 0 || b.FloorNum >= floorCount || !ReferenceEquals(floors[b.FloorNum], b.Floor) ? 5 : -1;
                if (no >= 0) { keepNo[no]++; continue; }
                if (!(b.Source["decorationImage"] is string img) || img.Length == 0 || img.StartsWith("prefab:", StringComparison.CurrentCultureIgnoreCase)) continue;
                if (!imageIds.TryGetValue(img, out int image)) { imageIds[img] = image = imageNames.Count; imageNames.Add(img); imageSprites.Add(b.Sprite); }
                if (!ReferenceEquals(imageSprites[image], b.Sprite)) continue;
                keepTag[i] = b.RemoveTags.Length != 0 ? -1 : KeepTags(b.Tags); keepAim[i] = b.MaskTarget == "NO TAG" ? -1 : KeepTag(b.MaskTarget); keepMask[i] = (byte)((int)b.Mask | (b.Place == DecPlacementType.Tile ? 0 : 128));   // 타일에 놓인 것만 타일 자리를 쓴다
                keepImage[i] = image; keepFloor[i] = b.FloorNum; keepMark[i] = 1;
                KeepFloor(b.FloorNum, b.Floor);
            }
            if (keepState == 1) { keepState = 2; var bo = all[0].selectionBordersObject; if (bo && *(long*)(*(long*)(EngineRead.Ptr(bo) + 0x20) + 8) != EngineRead.Ptr(bo.transform)) { keepState = -1; KeepWhy = "객체 목록"; Lg.I("[장식 그대로] 안 씀: 객체 목록 모양"); return; } }
            keepCount = n; int kept; fixed (byte* m = keepMark) fixed (int* o = keepAt) fixed (int* w = keepMiss) kept = sf_keep_decos((long*)(TileRest.Address(decoItems(all)) + 0x20), keepStore, keepStride, n, o, m, 0, w);
            if (kept < 0) { keepState = -1; KeepWhy = "줄 크기"; Lg.I("[장식 그대로] 안 씀: 줄 크기"); return; }
            var tagged = scrDecorationManager.instance.taggedDecorations; for (int k = 0; k < tagNames.Count; k++) tagSizes[k] = tagged.TryGetValue(tagNames[k], out var l) ? l.Count : 0;
            keepReady = true;
        }
        private static void KeepFloor(int n, scrFloor f) { if (floorUse[n] == 1) return; floorUse[n] = 1; floorSeen[n] = f; floorAt[n] = f.transform.position; }
        private static int KeepTags(HashSet<string> tags)
        {
            if (tags.Count == 1) foreach (var t in tags) return KeepTag(t);
            var a = new int[tags.Count]; int k = 0; foreach (var t in tags) a[k++] = KeepTag(t); tagSets.Add(a); return -1 - tagSets.Count;
        }
        private static int KeepTag(string t) { if (!tagIds.TryGetValue(t, out int id)) { tagIds[t] = id = tagNames.Count; tagNames.Add(t); tagSizes.Add(0); } return id; }
        internal static string KeepState() { return "켬 " + KeepOn + ", 상태 " + keepState + (KeepWhy.Length > 0 ? " (" + KeepWhy + ")" : "") + ", 찍어 둔 장식 " + keepCount + "개, 그대로 " + KeptAll + " (자리만 다시 " + KeptMoved + ", 타일 따라 " + KeptTile + ", 상자 켬 " + KeptBox + ") | 지난 비교에서 다른 까닭: 없음·모름 " + keepMiss[0] + " 객체 " + keepMiss[1] + " 시차 " + keepMiss[2] + " 안쪽 변환 " + keepMiss[3] + " 그리기 " + keepMiss[4] + " 테두리 " + keepMiss[6] + " 기다림 " + keepMiss[5] + " 뒤에 뺌(이미지 모름/마스크/고침/마스크 대상/그림) " + string.Join("/", keepOut) + " [" + keepTile + "]" + " | 안 찍음 " + string.Join("/", keepNo) + ", 카메라 " + (keepStill ? "그대로" : "다름 " + keepLook); }
    }
}
