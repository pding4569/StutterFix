using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 맵을 열 때 장식 이미지를 여러 코어에서 미리 풀어 둔다.
    //
    // 측정 (HELLO (BPM) 2026, 장식 2531개):
    //   scnGame.UpdateDecorationObjects 66.9초 중 TextureManager.LoadTexture 719번이 65.5초
    //   이미지는 평균 430만 화소, 800만 화소 넘는 것 99장, 최대 10000x10000. 원본 합계 약 13GB 픽셀.
    //   게임은 이것을 메인 스레드 한 곳에서 한 장씩 ReadAllBytes -> LoadImage 한다. 나머지 5개 코어는 논다.
    //
    // 방법:
    //   1) UpdateDecorationObjects 가 시작될 때, 게임과 같은 규칙으로 불러올 이미지 경로를 순서대로 뽑는다
    //   2) 작업 스레드들이 그 순서대로 파일을 읽고 PNG 를 풀어 둔다 (풀어 둔 양은 MaxPendingMB 까지만)
    //   3) LoadTexture 안의 두 호출만 바꾼다
    //        RDFile.ReadAllBytes(path)    -> 미리 풀어 둔 것이 있으면 그 표식을, 없으면 원래대로 읽기
    //        ImageConversion.LoadImage()  -> 표식이면 풀어 둔 픽셀을 그대로 넣기, 아니면 원래대로
    //      상태값, 이름, Apply, wrapMode 같은 나머지는 게임 코드 그대로 돈다.
    // JPG 는 libjpeg-turbo 로 푼다(TurboJpeg.cs, 유니티 결과와 바이트까지 같음을 확인).
    // 미리 못 푼 것(순서가 어긋난 것, 지원하지 않는 형식, 오류)은 전부 원래 방식으로 처리된다.
    public static partial class ImagePrefetch
    {
        internal static bool Enabled = true;
        internal static int MaxPendingMB = 1500;
        internal static string Last = "아직 안 함";   // 로그용 자세한 수치. 설정 창에는 아래 네 값만 짧게 보인다
        internal static int LastImages, LastStored; internal static double LastSeconds;

        private class Item
        {
            public string Path;
            public ImageOffloadRecord Offload;
            public long HashLength, HashTicks; public int HashSide; public bool HashWant, HashExtra, Rejecting;   // 압축을 시도하는 그림: 원본으로 남는 것이 정해질 때 내려놓기 기록(그림 해시)을 만든다
            public int Index;
            public int State;          // 0 대기, 1 푸는 중, 2 끝, 3 못 함(원래 방식), 4 가져감
            public int Width, Height, Format;
            public IntPtr Pixels;
            public long Size;
            public string DiskKey;
            public bool CachedBlocks;
            public float Factor = 1f;   // 큰 이미지 줄이기로 줄인 비율 (1 이면 그대로)
            public bool Extra;          // 추가 형식(흑백, 16비트)으로 푼 것: 개발자용에서 유니티 결과와 비교
            public bool Plain;          // 배경 미리 풀기: 외부 텍스처·압축 없이 픽셀만 넣는다
            public bool Jpg;            // libjpeg-turbo 로 푼 JPG
            public IntPtr Blocks; public long BlockSize; public bool Dxt5;   // 미리 압축한 DXT (없으면 Zero)
            public bool Bc7;            // VRAM 맞춤 압축: Blocks 가 BC7 (원본 해상도)
            public bool Bc7Reject;      // 캐시: 화질 미달이라 원본을 쓴다
            public long VisPixels;      // 보이는 픽셀(알파>0) 수: 화질 값의 분모
            public long Bc7Se;          // 압축한 줄들의 보이는 오차 제곱합(255^2 배)
            public bool Bc7Part;        // 2영역 모드까지 해 보는 두 번째 압축 중
            public int OrigW, OrigH;    // 줄였으면 원래 크기(메시 크기 보정)
            public int LogicalW, LogicalH;   // 4의 배수로 채웠으면 원래 크기(스프라이트 영역)
            public bool ResChecked;     // 해상도 고르기를 해 봄(캐시에 적는다)
            public bool Bc1;            // VRAM 맞춤 압축 중 불투명 이미지: Blocks 가 BC1(DXT1). 화질 미달이면 BC7 로 다시
            // 줄 묶음 압축: 전체 블록 줄, 다음에 나눠 줄 줄, 끝난 줄, 지금 압축 중인 묶음 수, 압축 그만둠(게임이 먼저 가져감), 다 됨
            public int Rows, NextRow, DoneRows, InFlight, Layout; public bool Abandoned, BlocksReady, Urgent;   // Urgent: 게임이 기다리는 중
            public bool PixelsOrphan, BlocksOrphan;
            public ulong[] Cells;   // 형태 칸(ShapeCellsCpu): 16x16 칸의 알파>0 표시   // 가져간 쪽이 풀기를 작업 스레드에 맡김 (압축 중인 묶음이 남아 있을 때)
            public ShapeCellsCpu.OpaqueInfo Opaque;
            public IntPtr Ext, ExtJob; public bool ExtBusy, ExtTried, ExtRgba;   // 외부 텍스처: 작업 스레드가 미리 만든 D3D11 텍스처 (ExtLoop)
        }

        private static readonly object gate = new object();
        private static List<Item> items = new List<Item>();
        private static Dictionary<string, Item> byPath = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase), byExact = new Dictionary<string, Item>(StringComparer.Ordinal);
        // 끝의 빈칸은 윈도우가 파일을 열 때 버린다("a.png " 도 열린다: PLUM MEGAMIX)
        private static bool ImageName(string path)
        {
            if (path[path.Length - 1] == ' ') path = path.TrimEnd(' ');
            return path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || TurboJpeg.Available && (path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));
        }
        // 게임은 이름 글자열마다 텍스처를 따로 만든다. 같은 파일을 대소문자만 다르게 부르면(HELLO "[p5]box.png" / "[P5]box.png") 두 번 불러오므로 우리도 두 번 준비한다.
        // 파일 경로는 처음 나온 것을 함께 쓴다(캐시·압축 계획이 같은 것을 가리키게)
        private static void Listed(List<Item> list, Dictionary<string, Item> seen, Dictionary<string, Item> exact, string path)
        {
            Item first; var it = new Item { Path = seen.TryGetValue(path, out first) ? first.Path : path.TrimEnd(' '), Index = list.Count };
            if (first == null) seen[path] = it;
            exact[path] = it; list.Add(it);
        }
        private static int next;
        internal static int PassedIndex => running ? next - 1 : -1;   // 작업 스레드가 이미 손댄 마지막 이미지(잠그지 않고 대충 본다)
        private static long pendingBytes;
        private static int consumed;   // 메인 스레드가 마지막으로 가져간 순번
        private static bool running;
        internal static bool Running { get { return running; } }   // 실시간 모니터가 "불러오는 중" 을 가릴 때 쓴다
        private static Thread[] workers = new Thread[0]; private static Thread starter;
        // Mono 의 Thread.Start 는 새 스레드가 실제로 돌기 시작할 때까지 기다린다. 코어가 다 바쁜 맵 열기에서 낮은 우선순위 스레드를 하나씩 켜면
        // 메인 스레드가 하나에 5~15ms 씩 섰다(DD 47ms, Arche 48ms). 켜는 일만 하는 스레드 하나에 맡긴다.
        internal static bool AsideOn = true;
        private static Thread StartAside(Thread[] list, Action failed)
        {
            if (!AsideOn) { foreach (var t in list) t.Start(); return null; }
            var s = new Thread(() => { try { foreach (var t in list) t.Start(); } catch { failed(); } }) { IsBackground = true, Name = "StutterFix.Start", Priority = System.Threading.ThreadPriority.AboveNormal };
            s.Start(); return s;
        }

        private static int used, fallback, notReady;
        private static double waitMs;
        private static long startTicks;
        private static long workerIdleTicks, workerFullTicks, firstTakeTicks, wReadTicks, wDecodeTicks, wCellsTicks;   // 작업 스레드가 쉰 시간(그중 풀어 둔 양 한도 때문), 메인이 처음 이미지를 가져간 때

        // ReadAllBytes 가 돌려준 "미리 풀어 둔 것" 표식. 이 배열 자체가 LoadImage 로 넘어온다.
        [ThreadStatic] private static Dictionary<byte[], Item> markers;

        // libdeflate.dll 은 모드 DLL 안에 넣어 두었다(업데이트로 모드 DLL 만 바뀌어도 같이 온다).
        // 모드 폴더에 같은 파일이 없거나 다르면 한 번 써 두고, 그 전체 경로로 불러온다. 이미 올라온 DLL 은 잠겨 있으므로
        // 내용이 같으면 쓰지 않는다. 어떤 이유로든 못 불러오면 원래 zlib(DeflateStream) 길로 푼다.
        private static void LoadNative()
        {
            string p = Extract("libdeflate.dll");
            if (p == null) NativeInflate.Status = "모드 안에 DLL 없음"; else NativeInflate.Init(p);
            Lg.I("[이미지] 빠른 압축 풀기(libdeflate): " + NativeInflate.Status);
            p = Extract("sfnative.dll");
            if (p == null) SfNative.Status = "모드 안에 DLL 없음"; else SfNative.Init(p);
            Lg.I("[이미지] 네이티브 필터 되돌리기·DXT 압축(sfnative): " + SfNative.Status);
            p = Extract("turbojpeg.dll");
            if (p == null) TurboJpeg.Status = "모드 안에 DLL 없음"; else TurboJpeg.Init(p);
            Lg.I("[이미지] JPG 풀기(libjpeg-turbo): " + TurboJpeg.Status);
        }

        // 이미지 미리 풀기를 꺼도 첫 판 FPS 떨어짐 막기(WindowGhost)가 sfnative 를 쓴다
        internal static void LoadSfNativeOnly()
        {
            if (SfNative.Ready) return;
            string p = Extract("sfnative.dll");
            if (p == null) SfNative.Status = "모드 안에 DLL 없음"; else SfNative.Init(p);
        }

        // 모드 DLL 안에 넣어 둔 네이티브 DLL 을 모드 폴더에 꺼내 두고 그 경로를 돌려준다(없으면 null). 이미 같은 파일이면 쓰지 않는다.
        private static string Extract(string name)
        {
            try
            {
                string path = Path.Combine(Main.Entry.Path, name);
                byte[] want;
                using (var s = typeof(ImagePrefetch).Assembly.GetManifestResourceStream("StutterFix." + name))
                {
                    if (s == null) return null;
                    want = new byte[s.Length];
                    int got = 0; while (got < want.Length) { int n = s.Read(want, got, want.Length - got); if (n <= 0) break; got += n; }
                }
                bool same = false;
                try { if (File.Exists(path)) { var have = File.ReadAllBytes(path); same = have.Length == want.Length && System.Linq.Enumerable.SequenceEqual(have, want); } } catch { }
                if (!same) { try { File.WriteAllBytes(path, want); } catch (Exception ex) { Lg.I("[이미지] " + name + " 쓰기 실패 (" + ex.Message + ")"); } }
                return path;
            }
            catch (Exception ex) { Lg.I("[이미지] " + name + " 꺼내기 실패: " + ex.Message); return null; }
        }

        internal static void ForgetInstall() { usPatched = false; RectSites = FileSites = 0; }
        internal static void Install(Harmony harmony)
        {
            try
            {
                var update = AccessTools.Method(typeof(scnGame), "UpdateDecorationObjects");
                var load = AccessTools.Method(typeof(TextureManager), "LoadTexture");
                if (update == null || load == null) { Lg.E("[이미지] 대상 없음"); return; }
                harmony.Hook(update,
                    prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(Begin)),
                    finalizer: new HarmonyMethod(typeof(ImagePrefetch), nameof(End)));
                var create = AccessTools.Method(typeof(scrDecorationManager), "CreateDecoration");
                if (create != null) harmony.Hook(create, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(CreatePrefix)), finalizer: new HarmonyMethod(typeof(ImagePrefetch), nameof(CreateFinalizer)));
                harmony.Hook(load, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(LoadTexturePrefix)),
                    transpiler: new HarmonyMethod(typeof(ImagePrefetch), nameof(Transpiler)), postfix: new HarmonyMethod(typeof(ImagePrefetch), nameof(BrokenImagePostfix)));
                harmony.Hook(load, postfix: new HarmonyMethod(typeof(ImagePrefetch), nameof(ExtSwapPostfix)) { priority = Priority.First });
                LoadNative();
                try { InstallEarly(harmony); } catch (Exception e) { Lg.I("[Image early] "+e.Message); }
                try { InstallBackdrop(harmony); } catch (Exception e) { Lg.I("[이미지] 배경 미리 풀기 설치 실패: " + e.Message); }

                // 게임 버그: 없는 이미지를 장식 여러 개가 쓰면, 두 번째 실패에서 오류 목록 Dictionary.Add 가
                // "같은 키" 예외를 내고 장식 불러오기가 통째로 멈춘다(DDONGSSADA3302 의 nev_text_-.png, 322/2770 에서 중단).
                // 이미 적힌 이름이면 다시 적지 않게 한다. 실패한 이미지에서만 불리므로 비용은 없다.
                var result = AccessTools.Method(typeof(scnEditor), "UpdateImageLoadResult");
                errorsField = AccessTools.Field(typeof(scnEditor), "errorImageResult");
                if (result != null && errorsField != null)
                    harmony.Hook(result, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(SkipDuplicateError)), postfix: new HarmonyMethod(typeof(ImagePrefetch), nameof(MarkBrokenResult)));

                // 맵 불러온 뒤 이미지 오류 안내창: 게임은 깨진 파일도 "알 수 없는 오류"(editor.dialog.imageError)로 적는다.
                // 이 모드가 깨졌다고 확인한 파일은 결과를 SFBroken 으로 적어 두고, 안내창을 만드는 동안에만 그 문구를 "깨진 파일"로 바꾼다.
                var show = AccessTools.Method(typeof(scnEditor), "ShowImageLoadResult", Type.EmptyTypes);
                if (show != null && errorsField != null)
                {
                    harmony.Hook(show, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(ShowPrefix)), finalizer: new HarmonyMethod(typeof(ImagePrefetch), nameof(ShowFinalizer)));
                    var rds = TypeNames.Find("RDString");
                    if (rds != null)
                        foreach (var m in rds.GetMethods(BindingFlags.Public | BindingFlags.Static))
                            if (m.Name == "Get" && m.ReturnType == typeof(string) && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(string))
                                harmony.Hook(m, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(RdStringPrefix)));
                }

                // 줄인 이미지의 스프라이트 크기 기준을 맞춘다 (texture, fileLastModified, isInternal, isFromBundle, pixelsPerUnit, spriteType)
                var spriteType = TypeNames.Find("TextureManager+CustomSprite") ?? TypeNames.Find("CustomSprite") ?? TypeNames.Find("ADOFAI.CustomSprite");
                if (spriteType != null) foreach (var ctor in spriteType.GetConstructors(AccessTools.all))
                {
                    var ps = ctor.GetParameters();
                    if (ps.Length < 5 || ps[0].ParameterType != typeof(Texture2D) || ps[4].Name != "pixelsPerUnit") continue;
                    harmony.Hook(ctor, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(SpritePrefix)));
                    var us = AccessTools.Method(typeof(scrVisualDecoration), "UpdateShader");
                    if (!usPatched)
                    {
                        var spriteCtor = ctor; var px1 = AccessTools.Method(typeof(scrVisualDecoration), "GetDecorationPixelsSizeInUnits"); var tsm = AccessTools.Method(typeof(scrVisualDecoration), "SetTextureScaleMultiplier");
                        harmony.Hook(spriteCtor, transpiler: new HarmonyMethod(typeof(ImagePrefetch), nameof(RectSizeTranspiler)));
                        if (px1 != null) harmony.Hook(px1, transpiler: new HarmonyMethod(typeof(ImagePrefetch), nameof(RectSizeTranspiler)));
                        if (tsm != null) harmony.Hook(tsm, transpiler: new HarmonyMethod(typeof(ImagePrefetch), nameof(FileSizeTranspiler)));
                        Lg.I("[이미지] 채운·줄인 그림 크기 보정: 스프라이트 영역 " + RectSites + "곳(4), 파일 크기 " + FileSites + "곳(2)");
                    }
                    if (us != null && !usPatched) { usPatched = true; harmony.Hook(us, transpiler: new HarmonyMethod(typeof(ImagePrefetch), nameof(UpdateShaderTranspiler))); Lg.I("[이미지] 줄인 그림의 메시 크기 보정 " + (MeshScaleSites == 2 ? "설치" : "자리를 못 찾음(" + MeshScaleSites + ")")); }
                    Lg.I("[이미지] 스프라이트 크기 보정 설치 (큰 이미지 줄이기용)");
                }
                Lg.I("[이미지] 미리 풀기 설치" + (swapped == 2 ? "" : " (LoadTexture 모양이 달라 적용 안 됨)"));
            }
            catch (Exception ex) { Lg.E("[이미지] 설치 실패: " + ex.Message); }
        }

        // ── 큰 이미지 줄이기 (선택) ──────────────────────────────────────
        // 이미지가 수천 장인 맵은 텍스처가 VRAM 을 넘쳐 GPU 가 프레임당 90ms 넘게 걸렸다(DDONGSSADA3302).
        // 긴 변이 MaxSide 를 넘는 이미지를 작업 스레드에서 풀자마자 줄인다. VRAM 과 로딩 시간이 같이 준다.
        // 스프라이트의 화면 크기는 "픽셀 수 / pixelsPerUnit(100)" 이라, 이미지만 줄이면 장식이 작아진다.
        // 그래서 줄인 비율만큼 pixelsPerUnit 도 줄여서(CustomSprite 생성자) 화면 크기는 그대로 둔다. 화질만 낮아진다.
        internal static int MaxSide;   // 0 = 끔, Auto(-1) = 자동, 그 외 = 긴 변 한도
        internal const int Auto = -1;
        private static volatile int sideNow;   // 이번 맵에 실제로 쓰는 한도 (자동이면 맵마다 정한다)
        private static int shrunkCount;
        private static long savedBytes;
        // 마지막으로 불러온 맵에서 실제로 줄인 결과 (실시간 모니터 VRAM 줄에 보여 준다)
        internal static int LastSide, LastShrunk;
        internal static bool AnyLoad;   // 미리 풀기로 맵을 한 번이라도 불러왔는가
        internal static float AfterLoadLogAt = -1f;
        internal static void LogAfterLoad()
        {
            if (AfterLoadLogAt < 0 || Time.realtimeSinceStartup < AfterLoadLogAt) return;
            AfterLoadLogAt = -1f;
#if AUTOTEST
            SystemMonitor.Mark("afteropen");
#endif
            try
            {
                var holder = scnGame.instance != null ? scnGame.instance.imgHolder : null;
                var c2 = holder != null && spritesField != null ? spritesField.GetValue(holder) as System.Collections.IDictionary : null;
                Lg.I(string.Format("[이미지] 맵 연 뒤: 올라와 있는 이미지 {0}장, VRAM 전체 {1:F0}MB / 게임 {2:F0}MB", c2 != null ? c2.Count : -1, SystemMonitor.VramUsedMB, SystemMonitor.VramGameMB));
                VramGuard.AfterOpen(SystemMonitor.VramUsedMB, SystemMonitor.VramGameMB);
                ImageOffload.NoteOpen(SystemMonitor.VramGameMB);
            }
            catch { }
        }
        internal static float LastSavedMB;
        private static readonly Dictionary<Texture2D, float> shrunk = new Dictionary<Texture2D, float>();

        // 자동: VramGuard 가 "VRAM 이 모자라 끊긴 맵" 에 기억해 둔 한도를 쓴다. 기억이 없으면 원본 그대로.
        internal static string AutoNote = "";


        // 다른 맵을 열 때 이전 맵의 이미지를 치운다.
        // 게임은 ReloadAssets 에서 "안 쓰는 것" 만 치우는데(MarkAllUnused -> ... -> Unload(onlyIfUnused)), 그 사이에
        // 옛 장식들이 한 번 더 초기화되며 옛 이미지를 "쓰는 중" 으로 다시 표시해서 하나도 안 치워졌다.
        // CICADA(2,740장) 다음에 Arche 를 열면 3,011장, VRAM 7.5GB 가 남았다(Arche 만 열면 4.2GB).
        // 새 맵이 쓸 수 있는 것은 "새 맵 폴더에 같은 이름, 같은 수정 시각의 파일이 있는 것" 뿐이다(게임도 그렇게 비교한다).
        // 그 밖의 것은 게임이 어차피 다시 쓰지 않으므로 내린다. 게임에 들어 있는 이미지(isInternal)와 번들은 건드리지 않는다.
        private static FieldInfo csInternal, csBundle, csModified;

        // now: 편집기 안에서 다른 맵을 열 때. 게임은 앞 맵 그림을 하나도 내리지 않으므로(scnGame.levelEditor 가 비어 MarkAllUnused 가 안 불림) 우리가 내리는데,
        // 비어 있는 VRAM 을 재기 전에 바로 지워야 새 맵이 앞 맵만큼 덜 비어 있다고 보고 더 줄이지 않는다.
        // 지워도 드라이버는 이 프레임 안에 돌려주지 않아(DD -> Windflower: 지운 직후에도 3,567MB) 잰 값에서 지운 만큼을 따로 뺀다:
        // (게임이 쓰는 양 - 그림이 하나도 없을 때 쓰던 양) x 내린 그림의 몫.
        internal static bool FreeFirst = true; private static float emptyGameMB = -1f, freedShare; private static int freedFrame = -1;
        internal static double FreePrevMs;
        private static double Nominal(Texture2D t)
        {
            if (!t) return 0;
            var f = t.format; double b = f == TextureFormat.DXT1 ? 0.5 : f == TextureFormat.BC7 || f == TextureFormat.DXT5 ? 1 : f == TextureFormat.RGB24 ? 3 : 4;
            return (double)t.width * t.height * b;
        }
        private static float FreedCredit(bool integrated)
        {
            float game = integrated ? SystemMonitor.SharedGameMB : SystemMonitor.VramGameMB;
            if (freedFrame != Time.frameCount) return 0f;
            return Math.Max(0f, game - (emptyGameMB > 0 ? emptyGameMB : 400f)) * freedShare;
        }
        private static void FreePreviousLevel(TextureManager holder, System.Collections.IDictionary cached, string dir, bool now = false)
        {
            try
            {
                if (csModified == null)
                {
                    var cs = AccessTools.Inner(typeof(TextureManager), "CustomSprite");
                    if (cs == null) return;
                    csInternal = AccessTools.Field(cs, "isInternal");
                    csBundle = AccessTools.Field(cs, "isFromBundle");
                    csModified = AccessTools.Field(cs, "fileLastModified");
                    if (csInternal == null || csBundle == null || csModified == null) { csModified = null; return; }
                }
                var unload = AccessTools.Method(typeof(TextureManager), "UnloadSprite");
                if (unload == null) return;
                var drop = new List<object>(); long t0 = Stopwatch.GetTimestamp(); double all = 0, gone = 0;
                // 새 맵이 쓰는 이름이 아니면 파일을 열어 볼 것도 없이 내린다(그림 수천 장의 파일 확인을 줄임)
                HashSet<string> wanted = null;
                if (now && scnGame.instance is scnGame g && g)
                {
                    wanted = new HashSet<string>(ImageNames(g), StringComparer.Ordinal);
                    foreach (var ev in g.events) if (ev.eventType == ADOFAI.LevelEventType.CustomBackground && evData(ev).TryGetValue("bgImage", out var bg) && bg is string bn) wanted.Add(bn);
                }
                foreach (System.Collections.DictionaryEntry e in cached)
                {
                    var key = e.Key as string;
                    var sp = e.Value;
                    if (key == null || sp == null) continue;
                    if ((bool)csInternal.GetValue(sp) || (bool)csBundle.GetValue(sp)) continue;
                    double size = now ? Nominal((sp as TextureManager.CustomSprite)?.texture) : 0; all += size;
                    if (wanted != null && !wanted.Contains(key)) { drop.Add(e.Key); gone += size; continue; }
                    bool usable = false;
                    try
                    {
                        var fi = new FileInfo(Path.Combine(dir, key));
                        usable = fi.Exists && fi.LastWriteTimeUtc == (DateTime)csModified.GetValue(sp);
                    }
                    catch { }
                    if (!usable) { drop.Add(e.Key); gone += size; }
                }
                foreach (var k in drop)
                    try
                    {
                        var tex = now ? (cached[k] as TextureManager.CustomSprite)?.texture : null;
                        unload.Invoke(holder, new[] { k });
                        if (tex) UnityEngine.Object.DestroyImmediate(tex);
                    }
                    catch { }
                if (now && drop.Count > 0) { ExtTex.Flush(); GL.Flush(); freedFrame = Time.frameCount; freedShare = all > 0 ? (float)(gone / all) : 0f; }
                FreePrevMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                if (drop.Count > 0) Lg.I("[이미지] 이전 맵 이미지 " + drop.Count + "장을 내림 (남은 것 " + cached.Count + "장) " + FreePrevMs.ToString("F0") + "ms");
            }
            catch (Exception ex) { Lg.I("[이미지] 이전 맵 이미지 내리기 실패: " + ex.Message); }
        }

        public static void SpritePrefix(Texture2D texture, ref float pixelsPerUnit) { AdjustPixelsPerUnit(texture, ref pixelsPerUnit); }

        // 줄인 텍스처의 메시 모드(마스크·반복 타일·셰이더 장식): 게임은 메시 크기를 texture.width/100 으로 정해 줄인 만큼 작게 그린다(스프라이트는 ppu 보정으로 맞다).
        // 원래 자동 줄이기에도 있던 문제(12-11 발견). UpdateShader 는 장식마다 매 프레임 불려 후처리를 걸면 비싸므로, 그 메시 크기 계산의
        // texture.width/height 읽기 두 곳만(뒤에 conv.r4, 100f 나눗셈이 오는 것) 원래 크기를 돌려주는 함수로 바꾼다(transpiler).
        // 크기를 바꾼 텍스처의 "원래 크기": [0,1] = 파일 그림 크기(줄이기 전, 채우기 전), [2,3] = 텍스처 안 스프라이트 영역(줄인 뒤, 채우기 전)
        // 채우기(4의 배수가 아닌 그림을 BC7 로): 오른쪽·위를 가장자리 픽셀로 채운 텍스처에 원래 크기 영역만 스프라이트로 쓴다.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture2D, int[]> texLogical = new System.Runtime.CompilerServices.ConditionalWeakTable<Texture2D, int[]>();
        private static bool usPatched; internal static int MeshScaleSites, RectSites, FileSites;
        public static int MeshTexW(Texture t) { int[] o; var t2 = t as Texture2D; return t2 != null && texLogical.TryGetValue(t2, out o) ? o[0] : t.width; }
        public static int MeshTexH(Texture t) { int[] o; var t2 = t as Texture2D; return t2 != null && texLogical.TryGetValue(t2, out o) ? o[1] : t.height; }
        public static int RectTexW(Texture t) { int[] o; var t2 = t as Texture2D; return t2 != null && texLogical.TryGetValue(t2, out o) ? o[2] : t.width; }
        public static int RectTexH(Texture t) { int[] o; var t2 = t as Texture2D; return t2 != null && texLogical.TryGetValue(t2, out o) ? o[3] : t.height; }
        internal static bool IsPadded(Texture2D t) { int[] o; return t != null && texLogical.TryGetValue(t, out o) && (o[2] != t.width || o[3] != t.height); }
        // 그 메서드 안의 Texture.width/height 읽기를 모두 바꾼다(스프라이트 영역 또는 파일 크기)
        private static IEnumerable<CodeInstruction> SwapSize(IEnumerable<CodeInstruction> code, string fw, string fh, ref int sites)
        {
            var list = new List<CodeInstruction>(code);
            var gw = AccessTools.PropertyGetter(typeof(Texture), "width"); var gh = AccessTools.PropertyGetter(typeof(Texture), "height");
            foreach (var c in list)
                if ((c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call) && c.operand is MethodInfo mi && (mi == gw || mi == gh))
                { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(ImagePrefetch), mi == gw ? fw : fh); sites++; }
            return list;
        }
        public static IEnumerable<CodeInstruction> RectSizeTranspiler(IEnumerable<CodeInstruction> code) { return SwapSize(code, nameof(RectTexW), nameof(RectTexH), ref RectSites); }
        public static IEnumerable<CodeInstruction> FileSizeTranspiler(IEnumerable<CodeInstruction> code) { return SwapSize(code, nameof(MeshTexW), nameof(MeshTexH), ref FileSites); }
        public static IEnumerable<CodeInstruction> UpdateShaderTranspiler(IEnumerable<CodeInstruction> code)
        {
            var list = new List<CodeInstruction>(code);
            var gw = AccessTools.PropertyGetter(typeof(Texture), "width"); var gh = AccessTools.PropertyGetter(typeof(Texture), "height");
            int n = 0;
            for (int i = 0; i + 2 < list.Count; i++)
            {
                var c = list[i];
                if (!(c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call) || !(c.operand is MethodInfo mi) || (mi != gw && mi != gh)) continue;
                if (list[i + 1].opcode != OpCodes.Conv_R4 || list[i + 2].opcode != OpCodes.Ldc_R4 || !(list[i + 2].operand is float fv) || fv != 100f) continue;
                c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(ImagePrefetch), mi == gw ? nameof(MeshTexW) : nameof(MeshTexH));   // 라벨은 그대로
                n++;
            }
            MeshScaleSites = n;
            return list;
        }
#if AUTOTEST
        // 시험 meshcheck: 메시 모드로 그리는 장식마다 메시 크기 / 스프라이트 크기(줄이지 않은 그림은 ppu 100 이면 1). 줄인 그림도 같아야 한다
        internal static string MeshCheck()
        {
            int nS = 0, nU = 0, badS = 0, badU = 0; double worst = 0;
            foreach (var d in UnityEngine.Object.FindObjectsByType<scrVisualDecoration>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                var mr = d.meshRenderer; var sr = d.spriteRenderer; if (mr == null || !mr.gameObject.activeInHierarchy || sr == null || sr.sprite == null) continue;   // 메시 모드 = meshRendererObj 켜짐
                var t = sr.sprite.texture; if (t == null || Math.Abs(sr.sprite.pixelsPerUnit * (texLogical.TryGetValue(t, out var oo) ? (float)oo[0] / oo[2] : 1f) - 100f) > 0.01f) continue;
                double r = mr.transform.localScale.x / sr.sprite.bounds.size.x; bool shr = oo != null;
                if (shr) { nS++; if (Math.Abs(r - 1) > 0.01) badS++; } else { nU++; if (Math.Abs(r - 1) > 0.01) badU++; }
                worst = Math.Max(worst, Math.Abs(r - 1));
            }
            return "메시 모드 장식: 줄인 그림 " + nS + "개(어긋남 " + badS + ") / 원본 " + nU + "개(어긋남 " + badU + "), 최대 차 " + worst.ToString("F4");
        }
#endif

        public static void AdjustPixelsPerUnit(Texture2D texture, ref float pixelsPerUnit)
        {
            float f;
            if (texture == null || !shrunk.TryGetValue(texture, out f)) return;
            shrunk.Remove(texture);
            pixelsPerUnit *= f;
        }

        private static FieldInfo errorsField;

        // 게임 버그: 파일은 있는데 이미지를 풀지 못하면(깨진 PNG) LoadTexture 가 null 을 돌려주면서 상태는 "성공" 으로 둔다.
        // 그러면 GetOrAddSprite 가 null 텍스처로 스프라이트를 만들다 null 예외를 내고, 맵 열기(장식 불러오기)가 그 자리에서 멈춘다.
        // 2026-10-04 ALPHA WYSI EX: nevCTF/nes_leeeeeeeeeeeetterbox_2-3-5.428571pp.png (4164x4164, 마지막 IDAT 체크섬 틀림·IEND 없음, 유니티 LoadImage 도 실패)
        // -> 장식 이동 45867번에서 멈춰 맵이 안 열림. 상태를 "오류" 로 바꾸면 게임이 없는 파일처럼 건너뛰고 오류 목록에 적는다.
        internal static int BrokenImages;
        // 게임은 실패한 이미지를 기억하지 않아, 그 이미지를 쓰는 장식마다 파일을 다시 읽고 유니티로 다시 풀다 실패한다
        // (ALPHA Arche: 깨진 3장을 70번, 메인 스레드 7.2초). 이번 불러오기에서 깨졌다고 확인된 파일은 다시 읽지 않고 바로 실패시킨다.
        // 게임이 보는 결과(null 텍스처 -> 위에서 "오류" -> 없는 파일처럼 건너뜀)는 같다.
        private static readonly HashSet<string> brokenThisLoad = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly byte[] BrokenMarker = new byte[1];
        private static int brokenSkipped;
        private static readonly HashSet<string> brokenSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public static void BrokenImagePostfix(Texture2D __result, ref ADOFAI.LoadResult status, string filePath)
        {
            if (running && loadT0 != 0) { loadTicks += Stopwatch.GetTimestamp() - loadT0; loadT0 = 0; }
            if ((object)__result != null || status != ADOFAI.LoadResult.Successful) return;
            status = ADOFAI.LoadResult.Error;
            if (running && filePath != null) brokenThisLoad.Add(filePath);
            if (filePath != null) brokenFiles.Add(FullPath(filePath));
            if (filePath != null && brokenSeen.Add(filePath) && BrokenImages++ < 20) Lg.I("[이미지] 풀 수 없는 이미지(파일이 깨짐), 게임이 건너뛰게 함: " + filePath);
        }

        // 깨졌다고 확인한 파일 (전체 경로, 이번 실행 동안)
        private static readonly HashSet<string> brokenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private const string BrokenKey = "SFBroken";
        private static bool showingImageResult;

        private static string FullPath(string p) { try { return Path.GetFullPath(p); } catch { return p; } }
        internal static bool IsBroken(string path) { return brokenFiles.Contains(FullPath(path)); }

        public static void MarkBrokenResult(scnEditor __instance, string name, ADOFAI.LoadResult loadResult)
        {
            if (loadResult != ADOFAI.LoadResult.Error || name == null || brokenFiles.Count == 0) return;
            try
            {
                string dir = Path.GetDirectoryName(ADOBase.levelPath ?? "");
                if (!brokenFiles.Contains(FullPath(Path.Combine(dir ?? "", name)))) return;
                var errors = errorsField.GetValue(__instance) as Dictionary<string, string>;
                string v;
                if (errors != null && errors.TryGetValue(name, out v) && v == "Error") errors[name] = BrokenKey;
            }
            catch { }
        }

        public static void ShowPrefix() { showingImageResult = true; }
        public static Exception ShowFinalizer(Exception __exception) { showingImageResult = false; return __exception; }

        public static bool RdStringPrefix(string __0, ref string __result)
        {
            if (!showingImageResult || __0 == null || !__0.EndsWith(BrokenKey, StringComparison.Ordinal)) return true;
            __result = SettingsWindow.T("깨진 파일", "Corrupted file");
            return false;
        }

        public static bool SkipDuplicateError(scnEditor __instance, string name)
        {
            try
            {
                var errors = errorsField.GetValue(__instance) as System.Collections.IDictionary;
                if (errors != null && name != null && errors.Contains(name)) return false;   // 이미 적혀 있다
            }
            catch { }
            return true;
        }

        private static int swapped;
        private static readonly FieldInfo spritesField = AccessTools.Field(typeof(TextureManager), "customSprites");

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var readAll = AccessTools.Method(typeof(RDFile), "ReadAllBytes");
            var loadImage = AccessTools.Method(typeof(ImageConversion), nameof(ImageConversion.LoadImage), new[] { typeof(Texture2D), typeof(byte[]) });
            var code = new List<CodeInstruction>(instructions);
            var exists = AccessTools.Method(typeof(RDFile), "Exists", new[] { typeof(string) });
            int a = -1, b = -1, e = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (exists != null && code[i].Calls(exists)) e = i;
                else if (readAll != null && code[i].Calls(readAll)) a = i;
                else if (loadImage != null && code[i].Calls(loadImage)) b = i;
            }
            swapped = 0;
            if (a < 0 || b < 0 || a > b) return code;
            code[a].operand = AccessTools.Method(typeof(ImagePrefetch), nameof(ReadAllBytes));
            code[b].operand = AccessTools.Method(typeof(ImagePrefetch), nameof(LoadImage));
            if (e >= 0 && e < a) code[e].operand = AccessTools.Method(typeof(ImagePrefetch), nameof(FileExists));
            swapped = 2;
            return code;
        }

        // LoadTexture 의 "파일이 있나" 를 대신한다. 이번 불러오기에서 작업 스레드가 방금 다 읽어 푼 파일은 디스크에 다시 묻지 않는다(DD 2,735장 71ms)
        internal static bool SkipExists = true; internal static int ExistsSkipped;
        public static bool FileExists(string path)
        {
            if (SkipExists && running && path != null)
                lock (gate)
                    if ((byExact.TryGetValue(path, out var it) || byPath.TryGetValue(path, out it)) && it.State == 2) { ExistsSkipped++; return true; }
            return RDFile.Exists(path);
        }

        // ── 첫 판부터 VRAM 부족 막기 ───────────────────────────────────
        // 예전에 "이미지 전체 크기로 어림해 그 안에 맞을 때까지 줄이기" 를 했다가 뺐다(VramGuard 설명: CICADA3302 는 13GB 인데도
        // 원본으로 끊김 없이 돌았고, 어림은 1024 까지 줄여 화질만 버렸다). 그래픽카드는 그 순간 쓰는 이미지만 올려 두기 때문이다.
        // 그래서 여기서는 끝까지 맞추지 않는다. 이미지 전체(RGBA 기준)가 지금 비어 있는 VRAM 의 1.25배를 넘으면 첫 단계(긴 변 3072)만
        // 쓴다 - 3072 보다 큰 이미지만 줄어든다. 더 내리는 것은 지금처럼 실제로 끊겼을 때만(VramGuard) 한다.
        // Hello (BPM) 2026: 원본 약 10.9GB, 첫 판에 VRAM 이 가득 차 130ms 씩 멈췄고, 3072 에서는 그 끊김이 없었다(이미지 84장 줄어듦).
        // 크기는 파일 머리(PNG IHDR, JPG SOF)만 읽는다.
        internal const int PredictSide = 3072;
        // VRAM 맞춤 압축: 예산 = 비어 있는 VRAM x 0.92, 화질 검사로 빠질 몫을 15% 더 잡고, 1MP 미만 이미지는 건드리지 않는다. 45dB 미만이면 원본으로.
        internal static float FitAllMaxRatio = 2.0f; internal static float FitBudgetRatio = 0.80f, FitMargin = 1.15f; internal const long FitMinPixels = 1024 * 1024; internal static double FitMinPsnr = 45.0;
        // 긴 변이 FitBigSide 를 넘는 이미지는 원래라면 줄일 것이라 BC7 기준을 낮춘다(HELLO: BC7 41~45dB 가 2048 줄이기 32~40dB 보다 낫다, 12-11)
        internal static int FitBigSide = 2048; internal static double FitMinPsnrBig = 35.0;
        internal static int FitRejectSide; internal static bool FitAllPlanned;   // 넘치는 맵: 화질 미달(캐시 표시)인 큰 이미지는 원본 대신 이 긴 변으로 줄여 올린다(0 이면 원본)
        // 낮춘 기준은 넘치는 맵(원래라면 줄일 그림)에서만. 넘치지 않는 맵에서는 대안이 원본이라 45dB
        private static double Bc7Gate(Item job) { return GateFor(job.Width, job.Height); }
        // 압축하고도 넘친 맵(1단계 이상): 큰 그림 35dB, 나머지 40dB(12-13 사용자 승인: DD 45dB 421~426 FPS·가끔 76~204ms -> 40dB 438~441·끊김 0). 그 밖 45dB.
        internal static double FitMinPsnrLow = 40.0;
        internal static double GateFor(int w, int h) { return FitLowGate ? (Math.Max(w, h) > FitBigSide ? FitMinPsnrBig : FitMinPsnrLow) : FitMinPsnr; }
        // 화질 미달로 원본이 남을 몫까지 세면 맵을 연 뒤 VRAM 이 거의 찰 맵(맵 연 뒤 88% 기준과 같은 자리)은 이번 열기부터 1단계 기준으로 (2026-12-20).
        // DD: 45dB 미달 1,808장이 원본으로 남아 7,003/7,949MB 로 열리고 391.8초에 31ms 끊김(곡 전체를 돌 때마다). 1단계(6,250MB)는 2판 모두 없음.
        // 미달은 압축해 봐야 알 수 있어, 첫 열기는 압축 도중에 넘칠 것이 보이는 순간 바꾼다. 바꾼 것은 맵을 연 뒤 1단계로 기억한다(VramGuard.AfterOpen).
        internal static bool FitBump = true, FitBumped; internal const double FitFullRatio = 0.95;
        // 첫 열기(빈 캐시)에서 실제로 넘친 뒤에 바꾸면 늦다(DD 7,777MB). 본 그림이 24장·전체의 6% 를 넘으면 그때까지의 미달 비율을 나머지에도 적용해 어림한다.
        private static double fitBaseMB, fitPlanRawMB, fitSeenMB, fitSeenSq, fitRejMB, fitFullMB;   // gate 안에서. 전부 압축됐을 때의 크기, 압축할 그림의 원본 합, 결과를 본 원본 합, 그중 미달, 넘침 기준(0 이면 안 봄)
        // 바꾼 뒤에도 45dB 기준으로 미달이었을 그림을 계속 센다: 다 보고 나니 원래 기준으로도 넉넉했으면 이 맵을 1단계로 기억하지 않는다
        internal static bool FitBumpNeeded { get { lock (gate) return fitFullMB <= 0 || fitBaseMB + fitRejMB * 0.75 > fitFullMB; } }
        private static int fitSeenN; internal static string FitBumpNote = "";
        private static void NoteFitLocked(int w, int h, bool reject)
        {
            if (fitFullMB <= 0) return;
            double raw = (double)w * h * 4 / 1048576.0; fitSeenMB += raw; fitSeenSq += raw * raw; fitSeenN++; if (reject) fitRejMB += raw;
            if (!reject || FitLowGate) return;
            double sure = fitBaseMB + fitRejMB * 0.75, guess = 0;
            if (fitSeenN >= 24 && fitSeenMB >= fitPlanRawMB * 0.06)
            {
                // 앞쪽 몇 장의 우연으로 넉넉한 맵(HELLO: 실제 4,517MB 인데 6,457MB 로 어림)을 바꾸지 않게, 미달 비율에서 표본 오차 하나를 뺀 값으로 어림한다
                double rate = fitRejMB / fitSeenMB, neff = fitSeenMB * fitSeenMB / Math.Max(1e-6, fitSeenSq);
                guess = fitBaseMB + fitPlanRawMB * 0.75 * Math.Max(0, rate - Math.Sqrt(rate * (1 - rate) / neff));
            }
            if (sure <= fitFullMB && guess <= fitFullMB) return;
            FitLowGate = true; FitBumped = true; FitBumpNote = string.Format("본 그림 {0:F0}/{1:F0}MB 중 미달 {2:F0}MB, 어림 {3:F0}MB > {4:F0}MB", fitSeenMB, fitPlanRawMB, fitRejMB, Math.Max(sure, guess), fitFullMB);
        }
        // 이번 계획에서 확실한 미달: 1단계 이상이면 낮춘 기준의 표시만(예전 45dB 표시는 다시 압축해 본다)
        internal static bool KnownReject(string p) { return FitLowGate ? AssetDiskCache.IsBc7RejectLow(p) : AssetDiskCache.IsBc7Reject(p); }
        internal static bool HasUsableBc7(string p) { return AssetDiskCache.HasBc7(p) && !(FitLowGate && AssetDiskCache.IsBc7Reject(p) && !AssetDiskCache.IsBc7RejectLow(p)); }
        private static bool HasUsableBc7ForPlan(string path, bool fast)
        {
            if (!fast) return HasUsableBc7(path);
            long length = AssetDiskCache.Bc7Length(path);
            return length > 0 && (!FitLowGate || length >= 256 || length == 104 + AssetDiskCache.LowRejectBlob);
        }
        private static long tkRes, tkPad, tkProbe, tkBc1;   // 첫 열기 나눠 보기(작업 스레드 합계)
        internal static bool ProbeEnabled = true; internal static int ProbeStep = 16; internal static double ProbeMargin = 1.5; internal static long ProbeRejects, ProbeBc1Skips;
        // (시험 빌드) 캐시가 있는데도 다시 압축하는 이유와 경로를 처음 40개만 적는다
        private static int cacheSkipLogged;
        [System.Diagnostics.Conditional("AUTOTEST")]
        private static void CacheSkip(string why, string path) { if (Interlocked.Increment(ref cacheSkipLogged) <= 40) Lg.I("[이미지] (시험) 캐시 다시 압축: " + why + " " + path); }
        // 이번 열기는 캐시가 모자라 원래 방식(뒤에서 압축 중): 맵 연 뒤 꽉 찬 것으로 압축 단계 기억을 줄이기 한도로 덮지 않는다
        internal static bool FitDeferred;
        // 초대형 맵(전부 압축해도 VRAM 2배 넘음)을 원래 규칙대로 줄인 크기. 0 이 아니면 그 크기에서 BC7(캐시 키에 크기)
        internal static int FitSide; internal static bool FitSideBc7 = true;
        internal static bool FitLowGate, FitPad; internal static bool PadEnabled = true; internal static long PadCount;
        private static HashSet<string> fitPaths; internal static string FitNote = "";
        internal static bool FitActive { get { return fitPaths != null && Bc7Planned > 0; } }
        internal static bool Bc7CacheRead = true;
        internal static bool FitAll; internal static long FitAllMinPixels = 64 * 64;   // 작은 그림도(64x64 이상, Windflower 484장 165MB)
        private static readonly int[] ResSteps = { 4, 2 };
        internal static bool ResPad = true; internal static int ResRefreshQueued, ResRefreshDone, ResRefreshSmaller;   // 줄인 뒤 채우기 / 예전 규칙으로 만든 캐시를 뒤에서 다시 본 수
        // 예전 규칙(줄인 크기가 4의 배수일 때만)이 재 보지 않고 넘긴 단계가 있는 그림인지. w, h 는 파일 크기, factor 는 캐시에 적힌 비율
        private static bool ResStale(int w, int h, float factor)
        {
            foreach (int k in ResSteps) if (1f / k < factor - 0.01f && w % k == 0 && h % k == 0 && (w % (4 * k) != 0 || h % (4 * k) != 0)) return true;
            return false;
        }
        private static bool ResWanted { get { return Main.Config != null && Main.Config.ImageFitResolution && SfNative.ResReady && SfNative.CanDownscale; } }
        internal static double ResProbeMargin = 3.0; internal static long ResProbeSkips;
        internal static double FitDownPsnr = 46.0; internal static long ResHalf, ResQuarter, ResSavedBytes;   // 해상도 고르기: 줄였다 늘린 화질 기준, 고른 수
        internal static double Bc1MinPsnr = 45.0; internal static long Bc1Used, Bc1Fallback; internal static double Bc1PsnrSum, Bc1PsnrMin = 99;   // 자동 시험 fitall: 조건에 맞는 이미지를 모두 BC7   // 자동 시험 bc7nocache: 첫 열기 압축 시간을 다시 잴 때
        internal static long Bc7Used, Bc7Rejected, Bc7Planned, Bc7Cached, Bc7EncodeTicks, Bc7SkippedRows, Bc7MainChunks; internal static double Bc7PsnrSum, Bc7PsnrMin = 99;
        internal static float PredictRatio = 1.25f;
        // 3072 로 줄여도 이미지 전체가 비어 있는 VRAM 의 몇 배를 넘으면 한 단계 더 (2048 까지).
        // 2026-11-29: 1536/1024 까지 내리면 화질이 눈에 띄게 떨어졌다(사용자). VRAM 이 곡 중에 넘치는 맵은 다 쓴 이미지 맡기기(ImageOffload)가 맡는다.
        // 2026-10-04 ALPHA WYSI EX(이미지 1520장, 원본 약 100GB): 3072 에서 전체가 비어 있는 VRAM 의 7.7배 -> 190~193초에 그리기·GPU 대기로
        // 31~42ms 프레임이 이어졌고, 2048(3.6배)에서는 같은 구간이 17ms 로 끊김 0 (sf_ab 2쌍: FPS 214 -> 281, 곡 중 최악 42 -> 17ms).
        // 원본으로 잘 돌던 CICADA3302 는 2.2배였다. 그래서 5배를 넘을 때만 더 내린다.
        internal static float PredictDeepRatio = 5f;
        private static readonly int[] DeepSides = { 2048 };
        private static readonly int[] ExtremeSides = { 1536, 1024, 768 };
        // 긴 변 side 로 줄였을 때 크기(MB): 압축 대상(cand)은 BC7(1바이트/픽셀, 줄인 크기가 4의 배수일 때), 나머지 RGBA
        private static double SizeAtBc7(List<KeyValuePair<string, long>> byPath, HashSet<string> cand, int side)
        {
            double b = 0;
            foreach (var kv in byPath)
            {
                int w = (int)(kv.Value >> 32), h = (int)(kv.Value & 0xffffffff);
                double f = Math.Max(w, h) > side ? (double)side / Math.Max(w, h) : 1.0;
                long ws = Math.Max(1, (int)(w * f)), hs = Math.Max(1, (int)(h * f));
                b += ws * (double)hs * (cand.Contains(kv.Key) && ws % 4 == 0 && hs % 4 == 0 ? 1 : 4);
            }
            return b / 1048576.0;
        }
        // 12-16: 장식·장식 이동 이벤트에서 이미지 이름을 한 번만 모은다(Predict·Begin 이 같은 순서로 두 번 훑고, 이벤트마다
        // ContainsKey + 인덱서로 사전을 두 번 찾았다. Arche FULL 장식 만들기 표본의 약 5%). LevelEvent 인덱서는 data[key] 를 object 로
        // 돌려주므로(TryGenericCast<object> 는 항상 성공) data.TryGetValue 한 번과 같다. 결과: 처음 나온 순서, 같은 글자열은 한 번.
        private static readonly AccessTools.FieldRef<ADOFAI.LevelEvent, Dictionary<string, object>> evData = AccessTools.FieldRefAccess<ADOFAI.LevelEvent, Dictionary<string, object>>("data");
        private static scnGame namesGame; private static List<string> namesList; private static int namesDecos, namesEvents;
        private static List<string> ImageNames(scnGame g)
        {
            int dc = g.decorations != null ? g.decorations.Count : 0, ec = g.events != null ? g.events.Count : 0;
            if (ReferenceEquals(namesGame, g) && namesList != null && namesDecos == dc && namesEvents == ec && namesFrame == Time.frameCount) return namesList;
            var list = new List<string>(); var seen = new HashSet<string>(StringComparer.Ordinal);
            Action<ADOFAI.LevelEvent> look = ev =>
            {
                if (ev == null) return;
                object v; if (!evData(ev).TryGetValue("decorationImage", out v)) return;
                var img = v as string;
                if (string.IsNullOrEmpty(img) || img.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) return;
                if (seen.Add(img)) list.Add(img);
            };
            foreach (var ev in g.decorations) if (!PlayTweaks.SkipDecoAtLoad(ev)) look(ev);
            if (!PlayTweaks.SkipMoveImagesAtLoad) foreach (var ev in g.events) if ((int)ev.eventType == 29) look(ev);
            namesGame = g; namesList = list; namesDecos = dc; namesEvents = ec; namesFrame = Time.frameCount;
            return list;
        }
        private static int namesFrame = -1;

        // 계획 전에 이미지 크기(머리 24바이트)와 BC7 캐시 길이를 작업 스레드 여러 개로 미리 구한다(DD: 메인 스레드에서 차례로 0.5초).
        // 결과는 같은 함수(ReadDims, AssetDiskCache.Bc7LengthAt)를 부른 값이고 순서·판단은 원래 반복문이 그대로 한다.
        internal static bool PredictParallel = true; internal static int PrewarmPaths; internal static double PrewarmMs;
#if AUTOTEST
        internal static bool PrewarmVerify = false; internal static int PrewarmChecked, PrewarmDiff;   // 시험 빌드 대조(다름 0 확인됨). 켜 두면 시험 빌드의 열기 시간을 부풀려(DD 약 0.4초) 기본 끔, sfield 로 켬
#endif
        private static System.Collections.Concurrent.ConcurrentDictionary<string, long> PredictPrewarm(scnGame g, string dir, bool dims = true)
        {
            long t0 = Stopwatch.GetTimestamp();
            var paths = new List<string>(); var seenRaw = new HashSet<string>(StringComparer.Ordinal); var seenP = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var img in ImageNames(g)) { if (!seenRaw.Add(img)) continue; string p = Path.Combine(dir, img); if (seenP.Add(p)) paths.Add(p); }
            var memo = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            if (paths.Count == 0 || paths.Count < 64 && !DimsIndex.On) return null;
            bool bc7 = AssetDiskCache.LenMemo != null && AssetDiskCache.Store != null;
            if (!dims && !bc7) return null;
            // 찾을 때와 같은 쪽(메인 스레드의 ThreadSide/KeySide)으로 채운다. 예전에는 0 으로 채워 KeySide 가 0 이 아니면 모두 빗나갔다.
            int side = AssetDiskCache.ThreadSide > 0 ? AssetDiskCache.ThreadSide - 1 : AssetDiskCache.KeySide;
            int threads = Math.Max(1, Math.Min(Math.Min(Environment.ProcessorCount - 1, 6), 1 + paths.Count / 8));
            if (dims) DimsIndex.Open();   // 지난번에 읽은 크기
            System.Threading.Tasks.Parallel.For(0, paths.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads }, () => new byte[24], (i, st, buf) =>
            {
                string p = paths[i];
                if (dims)
                {
                    string id = PersistentBlobCache.IdentOf(p);
                    if (DimsIndex.TryGet(id, out long known)) memo[p] = known;
                    else { long v = ReadDims(p, out int w, out int h, buf) ? ((long)w << 32) | (uint)h : -1; memo[p] = v; DimsIndex.Add(id, v); }
                }
                if (bc7) AssetDiskCache.MemoFill(p, side);
                return buf;
            }, _ => { });
            if (dims) DimsIndex.SaveLater();
            PrewarmPaths = paths.Count; PrewarmMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            return memo;
        }

        private static int Predict(scnGame g, string dir, out string why)
        {
            AssetDiskCache.MemoBegin();
            try { return PredictBody(g, dir, out why); }
            finally { AssetDiskCache.MemoEnd(); }
        }
        internal static bool VramFresh = true;
        private static int PredictBody(scnGame g, string dir, out string why)
        {
            why = "";
#if AUTOTEST
            long start = LoadRAudit.Start();
#endif
            try
            {
                long totalMB = SystemInfo.graphicsMemorySize;
                if (totalMB <= 0) return 0;
#if AUTOTEST
                SystemMonitor.Mark("predict");
#endif
                // 내장 그래픽은 그림을 시스템 RAM 에 둔다. 보고되는 크기는 RAM 의 절반 넘게 잡힌 공유 한도(학교 PC: RAM 15.7GB 에 8,978MB)이고
                // 전용 사용량은 0 으로 읽혀, 이미지 원본 4.9GB 맵을 "비어 있는 VRAM 6.6GB" 로 보고 원본 그대로 올렸다(게임 공유 3.7GB).
                // 게임 힙·윈도우와 같은 RAM 을 나누므로 RAM 의 35% 를 그림 몫으로 보고, 사용량은 게임의 공유 메모리로 읽는다.
                bool integrated = PcTune.Integrated;
                if (integrated)
                {
                    long ramShare = SystemInfo.systemMemorySize * 35L / 100;
                    if (ramShare > 0 && ramShare < totalMB) totalMB = ramShare;
                }
                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rawSeenP = new HashSet<string>(StringComparer.Ordinal);
                long bytes = 0; int big = 0, count = 0;
                var dims = new List<long>();   // 이미지마다 (가로 << 32 | 세로)
                var byPath = new List<KeyValuePair<string, long>>();
                var header = Main.Config?.LoadRPredict == true ? new byte[24] : null;
                var earlyHeaders = Main.Config?.LoadREarlyDims == true && early != null && ReferenceEquals(early.Game, g)
                    && string.Equals(early.Path, FullPath(g.levelPath), StringComparison.OrdinalIgnoreCase) ? early : null;
                var dimMemo = PredictParallel && earlyHeaders == null ? PredictPrewarm(g, dir) : null;
                Action<string> look = img =>
                {
                    if (!rawSeenP.Add(img)) return;
                    string p = Path.Combine(dir, img);
                    if (!seenPaths.Add(p)) return;
                    int w = 0, h = 0;
                    bool reused = earlyHeaders != null && earlyHeaders.TryHeader(p, out w, out h);
                    bool read;
                    if (!reused && dimMemo != null && dimMemo.TryGetValue(p, out long dm))
                    {
                        read = dm >= 0; if (read) { w = (int)(dm >> 32); h = (int)(dm & 0xffffffff); }
#if AUTOTEST
                        if (PrewarmVerify) { bool r2 = ReadDims(p, out int w2, out int h2, null); if (r2 != read || read && (w2 != w || h2 != h)) PrewarmDiff++; PrewarmChecked++; }
#endif
                    }
                    else read = reused || ReadDims(p, out w, out h, header);
#if AUTOTEST
                    if (LoadRAudit.Check)
                    {
                        bool other = ReadDims(p, out int ow, out int oh, reused || header != null ? null : new byte[24]);
                        bool same = read == other && (!read || w == ow && h == oh);
                        LoadRAudit.Dimension(same, reused);
                        if (!same) { read = other; w = ow; h = oh; }
                    }
#endif
                    if (!read) return;
                    bytes += (long)w * h * 4; count++; dims.Add(((long)w << 32) | (uint)h); byPath.Add(new KeyValuePair<string, long>(p, ((long)w << 32) | (uint)h));
                    if (Math.Max(w, h) > PredictSide) big++;
                };
                foreach (var img in ImageNames(g)) look(img);   // 노이펙 모드로 안 만들 장식은 빼고(ImageNames)
                double needMB = bytes / 1048576.0;
                int fresh = VramFresh ? SystemMonitor.Poke() : 0;   // 지난 맵이 비운 뒤의 값으로
#if AUTOTEST
                float stale = integrated ? SystemMonitor.SharedGameMB : SystemMonitor.VramUsedMB; var fsw = Stopwatch.StartNew(); bool gotFresh = SystemMonitor.WaitFresh(fresh, 60);
                if (fresh != 0) Lg.I("[이미지] VRAM 다시 읽기 " + (gotFresh ? "됨" : "못 기다림") + ": 기다림 " + fsw.Elapsed.TotalMilliseconds.ToString("F1") + "ms, " + stale.ToString("F0") + " -> " + (integrated ? SystemMonitor.SharedGameMB : SystemMonitor.VramUsedMB).ToString("F0") + "MB");
#else
                SystemMonitor.WaitFresh(fresh, 60);
#endif
                float used = integrated ? SystemMonitor.SharedGameMB : SystemMonitor.VramUsedMB;
                if (used <= 0) used = 1500f;   // 아직 못 읽었으면 게임 화면·메뉴 몫으로 어림
                float credit = FreedCredit(integrated);
                if (credit > 0) { used = Math.Max(used - credit, 0f); Lg.I("[이미지] 앞 맵 그림 몫 " + credit.ToString("F0") + "MB 는 곧 비는 것으로 봄 (게임 " + SystemMonitor.VramGameMB.ToString("F0") + "MB, 그림 없을 때 " + emptyGameMB.ToString("F0") + "MB)"); }
                else if (g.imgHolder != null && g.imgHolder.customSprites.Count < 4)
                { float game = integrated ? SystemMonitor.SharedGameMB : SystemMonitor.VramGameMB; if (game > 0 && (emptyGameMB < 0 || game < emptyGameMB)) emptyGameMB = game; }
                double freeMB = totalMB * 0.9 - used;
                string info = string.Format("이미지 {0}장 원본 약 {1:F0}MB, 비어 있는 VRAM 약 {2:F0}MB{4}, 3072 보다 큰 이미지 {3}장", count, needMB, freeMB, big, PcTune.Integrated ? " (내장 그래픽: RAM 의 35% 기준)" : "");
                // VRAM 맞춤 압축(실험): 넘칠 맵이면 줄이기 대신 큰 이미지부터 BC7(원본 해상도, 1/4)로. 예산에 들어가면 줄이지 않는다.
                lock (gate) { FitBumped = false; FitBumpNote = ""; fitFullMB = fitSeenMB = fitSeenSq = fitRejMB = 0; fitSeenN = 0; }
                fitPaths = null; FitNote = ""; FitRejectSide = 0; FitAllPlanned = false; FitLowGate = false; FitPad = false; FitDeferred = false; TightNote = ""; FitSide = 0; AssetDiskCache.KeySide = 0; HashSet<string> sideCand = null;
                bool gpuMap = IsGpuDecoMap(g.levelPath) && !DecoBake.DecodeReady;   // 배열을 만들 때 GPU 가 풀면 압축해도 형식이 갈리지 않는다(12-22)
                if (gpuMap && Main.Config != null && (Main.Config.ImageFitBc7 || Main.Config.ImageBc7All)) info += ", GPU 장식이 맡는 맵이라 VRAM 압축 안 함(형식이 갈리면 GPU 장식 배열이 깨진다)";
                if (!gpuMap && Main.Config != null && (Main.Config.ImageFitBc7 || Main.Config.ImageBc7All) && !TexCompress.Planned && SfNative.Bc7 && !PcTune.Integrated)
                {
                    int fitLevel = VramGuard.FitLevelFor(g.levelPath); bool deferred = false;
                    double budget = Math.Max(0, freeMB) * (FitBudgetRatio - 0.10 * fitLevel);
                    bool overflow = needMB > Math.Max(0, freeMB) * PredictRatio;
                    int rejectSide = overflow ? (fitLevel >= 1 ? 2048 : PredictSide) : 0;
                    FitLowGate = fitLevel >= 1;
                    // 4의 배수가 아닌 그림은 채워서 압축. v15 기능을 쓰는 맵은 장식을 메시(텍스처 전체 0~1)로 그릴 수 있어 채우지 않는다
                    bool padOk = PadEnabled && scrController.instance != null && scrController.instance.disableV15Features; FitPad = padOk;   // 화질 기준을 낮추는 것은 압축하고도 넘친 기록이 있을 때만
                    if (FitAll || Main.Config.ImageBc7All)
                    {
                        // 전부 압축(설정 ImageBc7All, 시험 fitall): 넘치지 않는 맵이어도 조건에 맞는 이미지를 모두 BC7 로 (VRAM·GPU 읽기 양을 줄였을 때 FPS 가 달라지는지)
                        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase); double sv = 0; int knownRej = 0;
                        var rest = new List<long>(); double bc7MB = 0;   // 압축하지 않고 올라갈 그림(미달·대상 아님)과 BC7 로 올라갈 크기
                        foreach (var kv in byPath)
                        {
                            long w0 = kv.Value >> 32, h0 = kv.Value & 0xffffffff;
                            if ((w0 % 4 != 0 || h0 % 4 != 0) && !padOk || w0 * h0 < FitAllMinPixels) { rest.Add(kv.Value); continue; }
                            all.Add(kv.Key);
                            if (KnownReject(kv.Key)) { knownRej++; rest.Add(kv.Value); } else { sv += w0 * h0 * 3 / 1048576.0; bc7MB += w0 * h0 / 1048576.0; }   // 지난번 화질 미달은 원본 크기로 센다
                        }
                        // 압축하고도 예산을 넘을 것 같을 때만 압축 대상이 아닌 큰 그림을 원래 규칙처럼 줄인다(넉넉하면 원본 그대로)
                        if (needMB - sv <= budget && fitLevel == 0) rejectSide = 0;
                        // 3072 로 줄여도 예산을 넘으면 처음부터 2048 로(맵 연 뒤 꽉 차서 다음 열기에 1단계로 올리던 것을 미리).
                        // PLUM MEGAMIX(12-13): 3072 는 VRAM 7.9/8GB 에서 곡 시작 1.5~5초에 시스템 램으로 밀린 약 400MB 가 다시 올라오며 50ms 프레임 60개(10판 중 3판), 2048 은 0.
                        if (rejectSide == PredictSide && bc7MB + SizeAt(rest, PredictSide) > budget) rejectSide = 2048;
                        // 다 압축하고 나머지를 2048 로 줄여도 비어 있는 VRAM 의 2배를 넘는 맵(ALPHA: 원본 약 100GB, BC7 로도 약 25GB)은 원본 크기 BC7 로 올리면 크게 넘치고,
                        // 뒤에서 원본 크기 그림 수천 장을 압축해야 한다. 이런 맵은 압축하지 않고 예전처럼 깊게 줄인다(아래 줄이기 규칙).
                        double estAll = bc7MB + SizeAt(rest, 2048);
                        if (FitBump && fitLevel == 0 && overflow && MaxSide == Auto && estAll > Math.Max(0, freeMB) * FitFullRatio && knownRej > 0 && estAll <= Math.Max(0, freeMB) * FitAllMaxRatio)
                        {
                            // 지난번 미달이 이미 캐시에 적혀 있어 시작 전에 안다: 1단계 기준으로 다시 센다
                            fitLevel = 1; FitLowGate = true; FitBumped = true; rejectSide = 2048; budget = Math.Max(0, freeMB) * (FitBudgetRatio - 0.10);
                            sv = 0; bc7MB = 0; knownRej = 0; rest.Clear();
                            foreach (var kv in byPath)
                            {
                                long w0 = kv.Value >> 32, h0 = kv.Value & 0xffffffff;
                                if (!all.Contains(kv.Key) || KnownReject(kv.Key)) { if (all.Contains(kv.Key)) knownRej++; rest.Add(kv.Value); } else { sv += w0 * h0 * 3 / 1048576.0; bc7MB += w0 * h0 / 1048576.0; }
                            }
                            estAll = bc7MB + SizeAt(rest, 2048);
                        }
                        if (FitBump && fitLevel == 0 && overflow && MaxSide == Auto) lock (gate) { fitBaseMB = bc7MB + SizeAt(rest, rejectSide > 0 ? rejectSide : int.MaxValue); fitPlanRawMB = bc7MB * 4; fitFullMB = Math.Max(1, freeMB) * FitFullRatio; }
                        if (all.Count > 0 && estAll > Math.Max(0, freeMB) * FitAllMaxRatio) { info += string.Format(", VRAM 전부 압축으로도 약 {0:F0}MB(비어 있는 VRAM 의 {1:F1}배)라 원래 규칙대로 줄이고", estAll, estAll / Math.Max(1, freeMB)); if (FitSideBc7) sideCand = all; }
                        else if (all.Count > 0 && Defer(all, info, ref why, byPath, freeMB)) { deferred = true; FitDeferred = true; info = why; }
                        else if (all.Count > 0) { fitPaths = all; FitRejectSide = rejectSide; FitAllPlanned = true; FitNote = string.Format("VRAM 전부 압축: {0}장 BC7 예정(약 {1:F0}MB 절약{2}{3})", all.Count, sv, knownRej > 0 ? ", 지난번 화질 미달 " + knownRej + "장은 원본으로 셈" : "", rejectSide > 0 ? ", 그래도 넘칠 것 같아 미달·대상 아닌 큰 그림은 긴 변 " + rejectSide + " 으로" : "") + TightNote; why = info + ", " + FitNote; return 0; }
                    }
                    // 지금 규칙이 줄이는 맵(원본 합 > 비어 있는 VRAM x 1.25)에서만 줄이기 대신 압축한다. 원본으로 도는 맵은 바꾸지 않는다.
                    if (!deferred && needMB > Math.Max(0, freeMB) * PredictRatio && needMB > budget)
                    {
                        byPath.Sort((x, y) => { long bx = (x.Value >> 32) * (x.Value & 0xffffffff), by = (y.Value >> 32) * (y.Value & 0xffffffff); return by.CompareTo(bx); });
                        double want = (needMB - budget) * FitMargin, saved = 0; var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in byPath)
                        {
                            if (saved >= want) break;
                            long w0 = kv.Value >> 32, h0 = kv.Value & 0xffffffff;
                            if ((w0 % 4 != 0 || h0 % 4 != 0) && !padOk || w0 * h0 < FitMinPixels) continue;
                            if (KnownReject(kv.Key)) continue;   // 지난번 화질 미달: 압축해도 원본으로 올라가니 계획에서 뺀다
                            set.Add(kv.Key); saved += w0 * h0 * 3 / 1048576.0;   // RGBA 4바이트 -> BC7 1바이트
                        }
                        if (saved >= want && Defer(set, info, ref why, byPath, freeMB)) { FitDeferred = true; }
                        else if (saved >= want)
                        {
                            fitPaths = set; FitRejectSide = fitLevel >= 1 ? rejectSide : 0;
                            FitNote = string.Format("VRAM 맞춤 압축{3}: {0}장 BC7 예정(약 {1:F0}MB 절약, 예산 {2:F0}MB)", set.Count, saved, budget, fitLevel > 0 ? " " + fitLevel + "단계" : "");
                            why = info + ", " + FitNote; return 0;
                        }
                        if (fitPaths == null && !FitNote.StartsWith("VRAM 압축: 캐시 없는"))
                        {
                            FitNote = string.Format("VRAM 맞춤 압축 불가: 모두 압축해도 {0:F0}MB 모자람 -> 줄이기", want - saved);
                            info += ", " + FitNote;
                        }
                        else info = why;
                    }
                }
                if (needMB > Math.Max(0, freeMB) * PredictRatio && big > 0)
                {
                    int side = PredictSide;
                    double atMB = SizeAt(dims, side);
                    foreach (int next in DeepSides)
                    {
                        if (atMB <= Math.Max(0, freeMB) * PredictDeepRatio) break;
                        side = next; atMB = SizeAt(dims, side);
                    }
                    if (side != PredictSide) info += string.Format(", 3072 로도 약 {0:F0}MB 라 더 줄임 -> 긴 변 {1} 에서 약 {2:F0}MB", SizeAt(dims, PredictSide), side, atMB);
                    // 2048 이 하한이지만(화질), 그 크기에서도 비어 있는 VRAM 의 5배를 넘으면 맵이 열리지도 않는다
                    // (ALPHA Arche CDF, 12-13: 2048 원본 형식 약 162GB·BC7 약 40GB, 원래 방식으로 여는 판에서 시스템 메모리가 바닥나 게임이 꺼짐).
                    // 그때만 1536·1024·768 로 더 내린다. 원래 방식으로 여는 판은 원본 형식으로, 줄인 크기 BC7 은 BC7 로 따로 센다(BC7 이 더 큰 크기에서 멈춘다).
                    Func<Func<int, double>, int, int> deeper = (mb, s0) =>
                    {
                        int sd = s0; double fm = mb(sd);
                        foreach (int next in ExtremeSides) { if (next >= sd) continue; if (fm <= Math.Max(0, freeMB) * PredictDeepRatio) break; sd = next; fm = mb(sd); }
                        return sd;
                    };
                    int sideRgba = deeper(S => SizeAt(dims, S), side);
                    if (sideRgba != side) info += string.Format(", {0} 에서도 약 {1:F0}MB 라 맵이 열리지 않을 수 있어 긴 변 {2}", side, SizeAt(dims, side), sideRgba);
                    // 초대형 맵: 줄인 크기에서 BC7(해상도는 원래 규칙과 같거나 더 크고 VRAM 약 1/4). 캐시 키에 크기를 넣는다.
                    if (sideCand != null && sideCand.Count > 0)
                    {
                        int sideBc7 = deeper(S => SizeAtBc7(byPath, sideCand, S), side);
                        int rc = VramGuard.CapFor(g.levelPath); if (rc > 0 && rc < sideBc7) sideBc7 = rc;   // 기억된 한도가 더 작으면 그 크기(풀 크기와 캐시 키 크기가 같아야 한다)
                        FitSide = sideBc7; AssetDiskCache.KeySide = sideBc7;
                        string why2 = info;
                        if (Defer(sideCand, info, ref why2)) { FitDeferred = true; info = why2 + string.Format("(뒤에서 긴 변 {0} BC7)", sideBc7); }
                        else { fitPaths = sideCand; FitAllPlanned = true; FitRejectSide = sideBc7; FitNote = string.Format("줄인 크기(긴 변 {0})에서 BC7 {1}장", sideBc7, sideCand.Count); info += ", " + FitNote; why = info; return sideBc7; }
                    }
                    why = info; return sideRgba;
                }
                why = info;
                return 0;
            }
            catch (Exception ex) { why = "어림 실패: " + ex.Message; return 0; }
#if AUTOTEST
            finally { LoadRAudit.End("image.predict", start); }
#endif
        }

        // 긴 변을 side 로 줄였을 때 이미지 전체 크기(RGBA, MB)
        private static double SizeAt(List<long> dims, int side)
        {
            double b = 0;
            foreach (long d in dims)
            {
                int w = (int)(d >> 32), h = (int)(d & 0xffffffff);
                double f = Math.Max(w, h) > side ? (double)side / Math.Max(w, h) : 1.0;
                b += Math.Max(1, (int)(w * f)) * (double)Math.Max(1, (int)(h * f)) * 4;
            }
            return b / 1048576.0;
        }

        // 이미지 가로·세로를 파일 머리에서 읽는다 (PNG: IHDR, JPG: SOFn 표시). 못 읽으면 false.
        private static bool ReadDims(string path, out int w, out int h, byte[] header = null)
        {
            w = h = 0;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
                {
                    var b = header ?? new byte[24];
                    if (fs.Read(b, 0, 24) < 24) return false;
                    if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
                    {
                        w = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19];
                        h = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
                        return w > 0 && h > 0;
                    }
                    if (b[0] != 0xFF || b[1] != 0xD8) return false;
                    // JPG: 표시(FF xx)를 따라가며 SOF0~SOF15(DHT C4, JPG C8, DAC CC 제외)를 찾는다
                    fs.Position = 2;
                    var m = header ?? new byte[9];
                    for (int guard = 0; guard < 512; guard++)
                    {
                        int x = fs.ReadByte();
                        while (x == 0xFF) x = fs.ReadByte();   // 채움 바이트
                        if (x < 0) return false;
                        int marker = x;
                        if (marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) continue;   // 길이 없는 표시
                        if (fs.Read(m, 0, 2) < 2) return false;
                        int len = (m[0] << 8) | m[1];
                        if (len < 2) return false;
                        if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                        {
                            if (fs.Read(m, 0, 5) < 5) return false;
                            h = (m[1] << 8) | m[2]; w = (m[3] << 8) | m[4];
                            return w > 0 && h > 0;
                        }
                        fs.Position += len - 2;
                        // 표시 사이에 FF 가 오도록: 다음 바이트가 FF 가 아니면 잘못된 파일
                        int nx = fs.ReadByte();
                        if (nx != 0xFF) return false;
                    }
                    return false;
                }
            }
            catch { return false; }
        }

        // ── 1) 불러올 순서 뽑기 ─────────────────────────────────────────
        // 게임의 장식 불러오기(UpdateDecorationObjects) 안에서 null 예외가 나면 맵 열기가 그 자리에서 멈춘다. 무엇이 비었는지 적는다.
        private static void WhyNull(scnGame g)
        {
            var sb = new System.Text.StringBuilder("[장식 불러오기] null 예외: ");
            sb.Append("controller ").Append(ADOBase.controller == null ? "없음" : "있음");
            sb.Append(", decManager ").Append(g.decManager == null ? "없음" : "있음");
            sb.Append(", imgHolder ").Append(g.imgHolder == null ? "없음" : "있음");
            sb.Append(", levelData ").Append(g.levelData == null ? "없음" : "있음");
            sb.Append(", levelPath ").Append(g.levelPath == null ? "없음" : "있음");
            if (g.levelData != null)
            {
                var d = g.levelData.decorations; var e = g.levelData.levelEvents;
                int dn = 0, en = 0, img = 0; string firstBad = null;
                if (d != null) for (int i = 0; i < d.Count; i++)
                    {
                        if (d[i] == null) { dn++; if (firstBad == null) firstBad = "장식 " + i; continue; }
                        try { bool a = d[i].active; string o; d[i].TryGet<string>("decorationImage", out o); }
                        catch (Exception ex) { dn++; if (firstBad == null) firstBad = "장식 " + i + ": " + ex.GetType().Name; }
                    }
                if (e != null) for (int i = 0; i < e.Count; i++)
                    {
                        if (e[i] == null) { en++; if (firstBad == null) firstBad = "이벤트 " + i; continue; }
                        if (e[i].eventType == ADOFAI.LevelEventType.MoveDecorations)
                        {
                            try { string o = null; if (e[i].TryGetAndSet("decorationImage", ref o, true) && !string.IsNullOrEmpty(o)) Path.Combine(Path.GetDirectoryName(g.levelPath), o); }
                            catch (Exception ex) { img++; if (firstBad == null) firstBad = "장식 이동 " + i + " (타일 " + e[i].floor + "): " + ex.GetType().Name; }
                        }
                    }
                sb.Append(", 장식 ").Append(d == null ? "목록 없음" : d.Count + "개 중 null " + dn);
                sb.Append(", 이벤트 ").Append(e == null ? "목록 없음" : e.Count + "개 중 null " + en);
                sb.Append(", 읽다 예외 난 장식 이동 ").Append(img);
                if (firstBad != null) sb.Append(", 처음: ").Append(firstBad);
            }
            Lg.I(sb.ToString());
        }

        public static void Begin(scnGame __instance)
        {
#if AUTOTEST
            BeginLoadBAudit();
#endif
            BackdropDrop();   // 배경 미리 풀기에서 쓰지 않은 것
            FlashSkip.FindEarly();   // 번쩍임 렌더러 찾기는 장식이 생기기 전에 (훑을 것이 적다, 열기 끝 FindNow 가 이 결과를 씀)
            if (!Enabled || swapped != 2) return;
            try
            {
                Stop(); PersistentBlobCache.IdentBegin();
                ExtTex.Flush();   // 앞 맵에서 지운 외부 텍스처를 이 맵 이미지보다 먼저 놓는다(렌더 스레드에서)
                string dir = Path.GetDirectoryName(__instance.levelPath);
                UploadBudget.Begin();
                sideNow = MaxSide > 0 ? MaxSide : MaxSide == Auto ? VramGuard.CapFor(__instance.levelPath) : 0;
                bool freed = false;
                if (FreeFirst && scnEditor.instance && spritesField != null && !string.Equals(__instance.levelPath, VramGuard.Level, StringComparison.OrdinalIgnoreCase)
                    && spritesField.GetValue(__instance.imgHolder) is System.Collections.IDictionary held && held.Count > 0)
                { freed = true; FreePreviousLevel(__instance.imgHolder, held, dir, true); }
                if (!string.Equals(__instance.levelPath, VramGuard.Level, StringComparison.OrdinalIgnoreCase)) { fitPaths = null; FitNote = ""; }   // 다른 맵의 압축 계획을 쓰지 않는다
                if (MaxSide == Auto)
                {
                    AutoNote = sideNow > 0 ? "자동: 전에 VRAM 이 모자라 끊긴 맵이라 긴 변 " + sideNow + " 으로 줄임" : "자동: 원본 그대로 (이 맵에서 VRAM 부족 끊김 기록 없음)";
                    // 같은 맵(에디터 편집·되돌리기 때도 여기로 온다)은 이번 실행에서 이미 정한 한도를 그대로 쓴다.
                    // 다시 어림하지 않아야 파일 수백 개를 매번 열지 않고, 한도가 바뀌어 이미지를 다시 불러오는 일도 없다.
                    bool sameLevel = string.Equals(__instance.levelPath, VramGuard.Level, StringComparison.OrdinalIgnoreCase);
                    if (sideNow == 0 && sameLevel && VramGuard.CurrentCap > 0) { sideNow = VramGuard.CurrentCap; AutoNote = "자동: 이번 실행에서 정한 긴 변 " + sideNow + " 그대로"; }
                    else if (sideNow > 0 && !sameLevel && Main.Config != null && (Main.Config.ImageFitBc7 || Main.Config.ImageBc7All))
                    {
                        // 예전에 줄이기로 기억된 맵도 맞춤 압축을 먼저 해 본다(줄이기 기록 때문에 압축 계획을 건너뛰던 빈틈, 12-11 HELLO)
                        string why; int pre = Predict(__instance, dir, out why);
                        if (fitPaths != null) { AutoNote = "자동: 줄이기 기록이 있지만 VRAM 맞춤 압축으로 (" + why + ")"; sideNow = FitSide > 0 ? FitSide : 0; }   // 줄인 크기 BC7 이면 그 크기로 풀어야 한다
                        else if (pre > 0 && pre < sideNow) { sideNow = pre; AutoNote = "자동: 줄이기 기록보다 더 줄여야 함 -> 긴 변 " + pre + " (" + why + ")"; }   // 기록(하한 2048)으로는 열리지 않는 맵
                    }
                    else if (sideNow == 0 && !sameLevel)
                    {
                        string why;
                        int pre = Predict(__instance, dir, out why);
                        if (pre > 0) { sideNow = pre; AutoNote = "자동: 첫 판부터 긴 변 " + pre + " 으로 줄임 (" + why + ")"; }
                        else if (why.Length > 0) AutoNote += " (" + why + ")";
                    }
                    Lg.I("[이미지] " + AutoNote);
                }
                if (Resilience.SafeMode && sideNow <= 0) { Lg.I("[이미지] 안전 모드: 줄일 필요가 없는 맵이라 원래 방식으로 불러옴"); return; }
                var list = new List<Item>();
                var seen = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase); var exact = new Dictionary<string, Item>(StringComparer.Ordinal);
                var cached = spritesField != null ? spritesField.GetValue(__instance.imgHolder) as System.Collections.IDictionary : null;
                if (!freed && cached != null && !string.Equals(__instance.levelPath, VramGuard.Level, StringComparison.OrdinalIgnoreCase))
                    FreePreviousLevel(__instance.imgHolder, cached, dir);

                // 같은 맵을 다시 여는데 이미 올라온 이미지가 지금 한도와 다른 크기면(자동이 이번부터 줄이기로 했거나 한도를 바꿈)
                // 그 이미지를 내려서 새 한도로 다시 불러오게 한다. 예전에는 이미 올라온 이미지를 그대로 써서, 게임을 다시 켜기
                // 전까지는 "줄임" 이라고 적고도 실제로는 원본이었다. 게임도 파일이 바뀌면 같은 방법(UnloadSprite)으로 다시 부른다.
                bool reload = cached != null && string.Equals(__instance.levelPath, VramGuard.Level, StringComparison.OrdinalIgnoreCase) && sideNow != VramGuard.CurrentCap;
                var unload = reload ? AccessTools.Method(typeof(TextureManager), "UnloadSprite") : null;
                int unloaded = 0;

                var rawSeenB = new HashSet<string>(StringComparer.Ordinal);   // 같은 이름 글자열은 경로 계산 한 번(12-14 Arche 장식 만들기 표본 4~9%)
                Action<ADOFAI.LevelEvent> add = ev =>
                {
                    if (ev == null || !ev.ContainsKey("decorationImage")) return;
                    var img = ev["decorationImage"] as string;
                    if (string.IsNullOrEmpty(img) || img.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) return;
                    if (cached != null && cached.Contains(img))   // 이미 불러온 이미지는 게임이 다시 풀지 않는다
                    {
                        if (unload == null) return;
                        try { unload.Invoke(__instance.imgHolder, new object[] { img }); unloaded++; } catch { return; }
                    }
                    if (!rawSeenB.Add(img)) return;   // 같은 글자열이면 같은 경로 -> 아래에서 이미 본 것
                    string path = Path.Combine(dir, img);
                    if (exact.ContainsKey(path)) return;
                    // PNG 와 JPG 만 (어느 쪽으로 풀지는 파일 머리로 정한다. 이름만 .jpg 인 PNG 도 있다)
                    if (!ImageName(path)) return;
                    Listed(list, seen, exact, path);
                };
                if (unload == null && Main.Config?.LoadBImageNamesOnce != false)
                {
                    // 같은 이름은 처음 나온 것만 본다: 아래 add 도 cached.Contains 면 그 이름을 늘 건너뛰고(unload 없음), 아니면 rawSeenB 로 한 번만 본다.
                    foreach (var img in ImageNames(__instance))
                    {
                        if (cached != null && cached.Contains(img)) continue;
                        if (!rawSeenB.Add(img)) continue;
                        string path = Path.Combine(dir, img);
                        if (exact.ContainsKey(path) || !ImageName(path)) continue;
                        Listed(list, seen, exact, path);
                    }
                }
                else
                {
                    foreach (var ev in __instance.decorations) if (!PlayTweaks.SkipDecoAtLoad(ev)) add(ev);
                    if (!PlayTweaks.SkipMoveImagesAtLoad) foreach (var ev in __instance.events) if ((int)ev.eventType == 29) add(ev);
                }
#if AUTOTEST
                if (LoadRAudit.Check && unload == null)
                {
                    // 대조: 옛 방식(이벤트마다 ContainsKey + 인덱서, 같은 순서)으로 다시 모은 경로 목록과 같은지
                    var oldList = new List<string>(); var oldSeen = new HashSet<string>(StringComparer.Ordinal); var oldRaw = new HashSet<string>(StringComparer.Ordinal);
                    Action<ADOFAI.LevelEvent> old = ev =>
                    {
                        if (ev == null || !ev.ContainsKey("decorationImage")) return;
                        var img = ev["decorationImage"] as string;
                        if (string.IsNullOrEmpty(img) || img.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) return;
                        if (cached != null && cached.Contains(img)) return;
                        if (!oldRaw.Add(img)) return;
                        string path = Path.Combine(dir, img);
                        if (!oldSeen.Add(path)) return;
                        if (!ImageName(path)) return;
                        oldList.Add(path);
                    };
                    foreach (var ev in __instance.decorations) if (!PlayTweaks.SkipDecoAtLoad(ev)) old(ev);
                    if (!PlayTweaks.SkipMoveImagesAtLoad) foreach (var ev in __instance.events) if ((int)ev.eventType == 29) old(ev);
                    int diff = oldList.Count == list.Count ? 0 : 1;
                    for (int i = 0; i < Math.Min(oldList.Count, list.Count); i++) if (!string.Equals(oldList[i].TrimEnd(' '), list[i].Path, StringComparison.OrdinalIgnoreCase)) diff++;
                    Lg.I("[이미지] 이름 한 번 모으기 대조: 옛 " + oldList.Count + "장 / 새 " + list.Count + "장, 다름 " + diff);
                }
#endif

                Lg.I(string.Format("[이미지] 맵 열기 전: 이미 올라와 있는 이미지 {0}장, VRAM 전체 {1:F0}MB / 게임 {2:F0}MB", cached != null ? cached.Count : -1, SystemMonitor.VramUsedMB, SystemMonitor.VramGameMB));
                if (unloaded > 0) Lg.I("[이미지] 한도가 바뀌어 이미 올라온 이미지 " + unloaded + "장을 다시 불러옴 (긴 변 " + (sideNow > 0 ? sideNow.ToString() : "원본") + ")");
                // 이미 올라온 이미지를 다시 쓰는 경우(같은 맵 다시 열기)에는 그때의 한도가 그대로 남는다
                VramGuard.OnLevelLoaded(__instance.levelPath, sideNow, list.Count >= 8);
                if (list.Count < 8) return;   // 몇 장 안 되면 그냥 원래대로

                lock (gate)
                {
                    items = list; byPath = seen; byExact = exact; next = 0; pendingBytes = 0; PixelPool.Begin(); running = true; consumed = -1;
                    used = fallback = notReady = 0; waitMs = 0; shrunkCount = 0; savedBytes = 0;
                    brokenThisLoad.Clear(); brokenSkipped = 0;
                    loadT0 = loadTicks = createTicks = 0; createDepth = createCount = 0;
                }
                startTicks = Stopwatch.GetTimestamp(); workerIdleTicks = workerFullTicks = firstTakeTicks = wReadTicks = wDecodeTicks = wCellsTicks = 0;
                putMs = fallbackMs = 0; fallbackNotes = 0; lateCompress = 0; compressWaitMs = 0; Bc7PartTried = Bc7PartWon = Bc7PartLost = 0; ShapeCellsCpu.FusedUsed = ShapeCellsCpu.FusedChecked = ShapeCellsCpu.FusedDiff = 0; Bc7Used = Bc7Rejected = Bc7Planned = Bc7Cached = 0; Bc7EncodeTicks = Bc7SkippedRows = Bc7MainChunks = 0; Bc1Used = Bc1Fallback = 0; PadCount = 0; ProbeRejects = ProbeBc1Skips = 0; tkRes = tkPad = tkProbe = tkBc1 = 0; ResHalf = ResQuarter = ResSavedBytes = 0; ResProbeSkips = 0; Bc1PsnrSum = 0; Bc1PsnrMin = 99; Bc7PsnrSum = 0; Bc7PsnrMin = 99;
                gcAtStart = GC.CollectionCount(0);
                // 로딩 동안 GC를 꺼 둔다. 지난번 로딩 중 GC가 13번 돌았다. 곡 중 GC 멈춤이 이미 끈 상태면 건드리지 않는다.
                if (!GcControl.Paused && UnityEngine.Scripting.GarbageCollector.GCMode == UnityEngine.Scripting.GarbageCollector.Mode.Enabled)
                {
                    try { UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Disabled; gcWasOn = true; }
                    catch { }
                }

                Compat.Refresh();   // PACL2 손실 압축이 켜져 있는지 (작업 스레드가 미리 압축할지 정한다)
                AdoptEarly(__instance);
                Resilience.Phase("맵 이미지 불러오는 중");
                // 코어 - 1 (최대 8). 메인 스레드가 대부분 기다리는 맵(Hello (BPM) 2026: 전체 11초 중 기다림 5초)은 작업 스레드가 많을수록
                // 좋지만, 장식이 많거나 미리 압축하는 맵은 메인 스레드도 바쁘다(Arche: 기다림 0.3~0.4초). 6코어 6스레드(i5-9400F)에서
                // 코어 수(6개)로 늘리자 메인 스레드의 넣기가 1.9초 -> 3.6~3.9초, 전체 17.5 -> 18.7~19.6초로 느려졌다(낮은 우선순위여도
                // 유니티의 렌더·잡 스레드와 코어를 나눠 쓴다). 그래서 코어 하나는 비워 두고, 스레드가 많은 CPU 는 최대 8개까지 쓴다.
                int n = OffloadWorkerCount;
                PngDecoder.ResetStats(); SfNative.ResetStats(); TurboJpeg.ResetStats(); jpgSeen = 0;
                PngDecoder.DownscaleVerifyAll = Edition.Dev && File.Exists(Path.Combine(Main.Entry.Path, "downscale-verify.txt"));   // 개발자용: 줄인 이미지 전부를 C# 과 비교
                maxTexture = SystemInfo.maxTextureSize;   // 유니티는 이보다 큰 이미지를 못 올린다(JPG 는 원래 방식으로 넘겨 같은 오류가 나게 한다)
                bool extOn = ExtWorker && ExtAllowedAtBegin() && ExtTex.Prepare();
                int extN = extOn ? Math.Max(1, ExtThreads) : 0;
                workers = new Thread[n + extN];
                for (int i = 0; i < n; i++)
                {
                    workers[i] = new Thread(Work) { IsBackground = true, Name = "StutterFix.Image" + i, Priority = System.Threading.ThreadPriority.BelowNormal };
                }
                for (int i = 0; i < extN; i++) workers[n + i] = new Thread(ExtLoop) { IsBackground = true, Name = "StutterFix.ImageExt" + i };
                starter = StartAside(workers, () => { lock (gate) { running = false; Monitor.PulseAll(gate); } });
                WarmFiles.ImagesStart();
                Lg.I("[이미지] " + list.Count + "장 미리 풀기 시작 (작업 스레드 " + n + "개" + (TexCompress.Planned ? ", DXT 로 미리 압축: " + (Compat.Pacl2Lossy ? "PACL2 손실 압축" : "저사양 옵션") : "") + (Compat.QuartzPreloadsYielded > 0 ? ", Quartz 미리 불러오기 대신 " + Compat.QuartzPreloadsYielded + "번" : "") + ")");
            }
            catch (Exception ex) { Lg.E("[이미지] 시작 실패: " + ex.Message); Stop(); }
            finally { if (!running) PersistentBlobCache.IdentEnd(); }
        }

        // 외부 텍스처 스레드: BC7/BC1 블록이 준비된 그림을 게임이 가져가기 전에 D3D11 텍스처로 만들어 둔다(ExtTex).
        // 메인 스레드는 Texture2D.CreateExternalTexture 로 감싸기만 한다. 메인에서 만들면 드라이버 복사가 그대로 남아 오히려 느렸다
        // (HELLO 넣기 0.83 -> 1.03초, DD 1.4 -> 1.8초). D3D11 장치의 생성 함수는 여러 스레드에서 불러도 된다(한 스레드 전용 장치면 Prepare 가 거절).
        internal static bool ExtWorker = true; internal static int ExtThreads = Math.Max(1, Math.Min(3, Environment.ProcessorCount / 2));   // 외부 텍스처를 만드는 스레드 수(PLUM 넣기 1,050 -> 710ms)
        static bool ExtAllowedAtBegin()
        {
#if AUTOTEST
            if (uploadAudit != null) return false;
#endif
            return ExtTex.Enabled;
        }
        private static void ExtLoop()
        {
            int cursor = 0; bool rgbaOn = ExtTex.RgbaReady && !TexCompress.Planned;
            try
            {
                while (true)
                {
                    Item job = null;
                    lock (gate)
                    {
                        while (running)
                        {
                            for (int i = cursor; i < items.Count && i < cursor + 96; i++)
                            {
                                var it = items[i];
                                if (it.State >= 3 || it.ExtTried) { if (i == cursor) cursor++; continue; }
                                if (it.State != 2) continue;
                                if (it.Bc7 && it.Blocks != IntPtr.Zero && it.BlocksReady && !it.Abandoned) { job = it; break; }
                                // 원본을 넣을 그림: 압축 안 함(또는 화질 미달로 그만둠), 압축 중인 묶음 없음 (LoadImageCore 의 RGBA 길과 같은 조건)
                                if (rgbaOn && it.Pixels != IntPtr.Zero && it.Format == (int)TextureFormat.RGBA32 && it.InFlight == 0 && !it.CachedBlocks
                                    && (!it.Bc7 || it.Abandoned) && !(it.Blocks != IntPtr.Zero && (it.BlocksReady || !it.Abandoned))) { job = it; break; }
                            }
                            if (job != null) break;
                            Monitor.Wait(gate, 20);
                        }
                        if (!running || job == null) return;
                        job.ExtBusy = true; job.ExtTried = true;
                    }
                    IntPtr nat = IntPtr.Zero, merged = IntPtr.Zero; bool rgba = !(job.Bc7 && job.Blocks != IntPtr.Zero && job.BlocksReady && !job.Abandoned);
                    try { merged = rgba ? ExtTex.PrepareMerged(job.Width, job.Height, 4, job.Pixels, job.Size) : ExtTex.PrepareMerged(job.Width, job.Height, job.Bc1 ? 8 : 16, job.Blocks, job.BlockSize); nat = merged != IntPtr.Zero ? IntPtr.Zero : rgba ? ExtTex.CreateNativeRgba(job.Width, job.Height, job.Pixels, job.Size) : ExtTex.CreateNative(job.Width, job.Height, job.Bc1, job.Blocks, job.BlockSize); } catch { nat = IntPtr.Zero; }
                    lock (gate) { job.Ext = nat; job.ExtJob = merged; job.ExtRgba = rgba; job.ExtBusy = false; Monitor.PulseAll(gate); }
                }
            }
            catch (Exception e) { Lg.I("[이미지] 외부 텍스처 스레드 멈춤: " + e.Message); }
        }

        // ── 2) 작업 스레드 ─────────────────────────────────────────────
        // 압축은 이미지 하나를 블록 줄 묶음(ChunkRows)으로 나눠 여러 작업 스레드가 함께 한다. 큰 이미지(7680x4320)를 스레드 하나가 하면
        // 2.5초가 걸려 그 사이 게임이 가져가 버렸다(2026-09-26: 29장이 늦음). 게임이 곧 가져갈 이미지(앞쪽)부터 압축한다.
        // 풀어 둔 것이 2장 이상 기다리고 있으면 압축을, 아니면 다음 이미지 풀기를 먼저 한다(풀기가 밀리면 게임이 풀기를 기다린다).
        private const int ChunkRows = 16;

        // gate 안에서: 가장 앞의 압축할 거리
        private static Item NextCompressJob(out int ahead)
        {
            ahead = 0; Item job = null;
            for (int i = Math.Max(0, consumed); i < next && i < items.Count; i++)
            {
                var c = items[i];
                if (c.State != 2) continue;
                ahead++;
                if (job == null && c.Blocks != IntPtr.Zero && !c.Abandoned && c.NextRow < c.Rows) job = c;
            }
            return job;
        }

#if AUTOTEST
        internal static int RawNoRecord;   // 기록이 필요한데 없이 원본으로 넣은 PNG(파일이 바뀐 경우 말고는 0 이어야 한다)
#endif
        private static ImageOffloadRecord RecordOf(Item it, IntPtr px, long size, int w, int h)
        {
            try { return ImageOffloadRecord.Capture(it.Path, it.HashLength, it.HashTicks, px, checked((int)size), w, h, it.HashSide, it.HashExtra); }
            catch { return null; }   // Missing provenance excludes only offloading.
        }
        // 화질 미달로 원본을 쓰기로 정해졌다(gate 안에서 부른다). 기록이 필요하면 바로 놓아 주지 않고, 해시를 만든 뒤에 놓는다(메인 스레드가 기록 없는 원본을 가져가지 않게)
        private static void RejectLocked(Item job)
        {
            Bc7Rejected++;
            if (job.HashWant) { job.HashWant = false; job.Rejecting = true; job.NextRow = job.Rows; job.InFlight++; } else job.Abandoned = true;
        }

        // 압축 묶음 하나(블록 줄 [r0, r1)). 작업 스레드와, 압축을 기다리는 메인 스레드(HelpCompress)가 함께 쓴다. 부르기 전에 gate 안에서 InFlight++ 해 둔다.
        // BC7 은 압축기가 돌려주는 보이는 오차를 모아 화질을 정한다(따로 다시 읽어 비교하지 않는다). 모은 오차만으로 이미 기준 미만이 확실하면 남은 줄은 압축하지 않는다.
        private static void RunChunk(Item job, IntPtr jpx, IntPtr jbl, int r0, int r1)
        {
            long t0 = Stopwatch.GetTimestamp(); long se = 0;
            try { unsafe { if (job.Bc7 && job.Bc1) SfNative.EncodeRows((byte*)jpx, job.Width, job.Height, job.Layout, false, (byte*)jbl, r0, r1); else if (job.Bc7) se = job.Bc7Part ? SfNative.Bc7EncodeRowsPart((byte*)jpx, job.Width, job.Height, job.Layout, (byte*)jbl, r0, r1) : SfNative.Bc7EncodeRows((byte*)jpx, job.Width, job.Height, job.Layout, (byte*)jbl, r0, r1); else SfNative.EncodeRows((byte*)jpx, job.Width, job.Height, job.Layout, job.Dxt5, (byte*)jbl, r0, r1); } }
            catch { lock (gate) job.Abandoned = true; }
            Interlocked.Add(ref TexCompress.EncodeTicks, Stopwatch.GetTimestamp() - t0);
            if (job.Bc7) Interlocked.Add(ref Bc7EncodeTicks, Stopwatch.GetTimestamp() - t0);
            if (job.Bc7 && job.Bc1) Interlocked.Add(ref tkBc1, Stopwatch.GetTimestamp() - t0);
            byte[] cachedCopy = null;
            var cache = AssetDiskCache.Store;
            bool cacheComplete = false;
            if (cache != null && job.DiskKey != null && !job.Extra && !job.Jpg && !job.Bc7)
            {
                lock (gate) cacheComplete = !job.Abandoned && job.DoneRows + r1 - r0 >= job.Rows;
                if (cacheComplete) try
                {
                    if (job.BlockSize <= 64L * 1024 * 1024)
                    { cachedCopy = new byte[(int)job.BlockSize]; Marshal.Copy(jbl, cachedCopy, 0, cachedCopy.Length); }
                }
                catch { cachedCopy = null; }
            }
            bool bc7Done = false, bc7Reject = false, bc1Check = false, lowMark = false; double ps = 0;
            lock (gate)
            {
                job.InFlight--;
                job.DoneRows += r1 - r0;
                if (job.Bc7 && !job.Bc1 && !job.Abandoned && !job.Rejecting)
                {
                    job.Bc7Se += se;
                    if (job.Bc7Se > Bc7SeLimit(job) * (CanRetryPart(job) ? Math.Pow(10.0, PartWindowDb / 10.0) : 1.0)) { Interlocked.Add(ref Bc7SkippedRows, job.Rows - job.NextRow); RejectLocked(job); bc7Reject = true; lowMark = FitLowGate; NoteFitLocked(job.Width, job.Height, true); }
                }
                if (job.DoneRows >= job.Rows && !job.Abandoned && !job.Rejecting)
                {
                    if (job.Bc7 && job.Bc1) { bc1Check = true; job.InFlight++; }
                    else if (job.Bc7)
                    {
                        ps = Bc7PsnrOf(job);
                        if (ps >= Bc7Gate(job)) { bc7Done = true; NoteFitLocked(job.Width, job.Height, ps < FitMinPsnr); Bc7PsnrSum += ps; if (ps < Bc7PsnrMin) Bc7PsnrMin = ps; if (job.Bc7Part) Bc7PartWon++; }
                        else if (CanRetryPart(job) && ps >= Bc7Gate(job) - PartWindowDb)
                        {
                            // 기준 바로 아래: 같은 블록 자리에 2영역 모드까지 해 보는 압축으로 처음부터 다시(BC1 미달 때와 같은 방식)
                            job.Bc7Part = true; job.NextRow = 0; job.DoneRows = 0; job.Bc7Se = 0; Bc7PartTried++;
                        }
                        else { if (job.Bc7Part) Bc7PartLost++; RejectLocked(job); bc7Reject = true; lowMark = FitLowGate; NoteFitLocked(job.Width, job.Height, true); }
                    }
                    else job.BlocksReady = true;
                }
                // 디스크 캐시용 복사는 게임에 넘기기(BlocksReady) 전에 한다: 넘긴 뒤에는 메인 스레드가 블록을 넣고 풀어 버릴 수 있다(12-10 두 번째 열기 24장 다시 압축)
                if (bc7Done) job.InFlight++;
                ReleaseIfDone(job);
                Monitor.PulseAll(gate);
            }
            if (bc1Check)
            {
                // BC1 화질 검사(한 번 더 읽음, BC1 은 압축이 가벼워 감당할 만함). 미달이면 블록 자리를 BC7 크기로 바꿔 처음부터 다시 압축한다
                long tq0 = Stopwatch.GetTimestamp(); double p1 = 0; try { unsafe { p1 = SfNative.Dxt1Psnr((byte*)jpx, job.Width, job.Height, job.Layout, (byte*)jbl); } } catch { p1 = 0; }
                Interlocked.Add(ref tkBc1, Stopwatch.GetTimestamp() - tq0);
                lock (gate)
                {
                    job.InFlight--;
                    if (!job.Abandoned && p1 >= Bc1MinPsnr) { bc7Done = true; NoteFitLocked(job.Width, job.Height, false); job.InFlight++; Bc1Used++; Bc1PsnrSum += p1; if (p1 < Bc1PsnrMin) Bc1PsnrMin = p1; }
                    else if (!job.Abandoned)
                    {
                        long ns = (long)(job.Width / 4) * (job.Height / 4) * 16; IntPtr nb = IntPtr.Zero;
                        try { nb = PixelPool.Alloc((IntPtr)ns); } catch { nb = IntPtr.Zero; }
                        if (nb == IntPtr.Zero) job.Abandoned = true;
                        else
                        {
                            PixelPool.Free(job.Blocks); job.Blocks = nb; pendingBytes += ns - job.BlockSize; job.BlockSize = ns;
                            job.Bc1 = false; job.NextRow = 0; job.DoneRows = 0; job.Bc7Se = 0; Bc1Fallback++;
                        }
                    }
                    ReleaseIfDone(job);
                    Monitor.PulseAll(gate);
                }
            }
            if (bc7Done)
            {
                byte[] copy = null; bool later = false;
                // 쓰기 전담 스레드로(블록을 복사해 간다). 못 받으면 예전처럼 여기서 쓴다
                try { var lc = AssetDiskCache.Store; if (lc != null) later = CacheWriter.Blocks(lc, AssetDiskCache.Bc7Key(job.Path), jbl, job.BlockSize, job.Width, job.Height, job.Format, job.Factor, job.ResChecked, job.LogicalW, job.LogicalH); } catch { }
                if (!later && AssetDiskCache.Store != null && job.BlockSize <= 64L * 1024 * 1024)
                    try { copy = new byte[(int)job.BlockSize]; Marshal.Copy(jbl, copy, 0, copy.Length); } catch { copy = null; }
                lock (gate)
                {
                    job.InFlight--;
                    if (!job.Abandoned) job.BlocksReady = true;
                    ReleaseIfDone(job);
                    Monitor.PulseAll(gate);
                }
                var bcache = AssetDiskCache.Store;
                if (bcache != null && copy != null)
                    try { if (bcache.Write(AssetDiskCache.Bc7Key(job.Path), AssetDiskCache.PackBc7(job.Width, job.Height, job.Format, job.Factor, job.ResChecked, job.LogicalW, job.LogicalH, copy))) Interlocked.Increment(ref AssetDiskCache.Bc7Writes); } catch { }
            }
            else if (bc7Reject)
            {
                if (job.Rejecting)
                {
                    var record = RecordOf(job, jpx, job.Size, job.Width, job.Height);
                    lock (gate) { job.InFlight--; if (!job.Abandoned) job.Offload = record; job.Abandoned = true; ReleaseIfDone(job); Monitor.PulseAll(gate); }
                }
                // 화질 미달 표시를 남겨 다음 열기에서는 압축하지 않는다
                var bcache = AssetDiskCache.Store;
                if (bcache != null)
                    try { string rk = AssetDiskCache.Bc7Key(job.Path); byte[] rb = AssetDiskCache.PackBc7Reject(job.Width, job.Height, job.Format, lowMark); if (!CacheWriter.Bytes(bcache, rk, rb) && bcache.Write(rk, rb)) Interlocked.Increment(ref AssetDiskCache.Bc7Writes); } catch { }
            }
            // No gate or native pointer is held during disk I/O.
            if (cachedCopy != null) try
            {
                if (job.DiskKey == AssetDiskCache.ImageKey(job.Path, sideNow))
                    if (cache.Write(job.DiskKey, AssetDiskCache.PackDxt(job.Width, job.Height, job.Format, job.Factor, job.Dxt5, cachedCopy))) Interlocked.Increment(ref AssetDiskCache.DxtWrites);
            }
            catch { }
        }

        // 보이는 오차 제곱합(압축기 단위 = 255^2 배)의 PSNR, 그리고 기준(FitMinPsnr) 미만이 되는 합
        private static double Bc7PsnrOf(Item job)
        {
            double mse = job.Bc7Se / 65025.0 / ((double)Math.Max(1, job.VisPixels) * 4);   // 보이는 픽셀 기준(투명 바탕이 화질 값을 부풀리지 않게, 12-11)
            return mse <= 0 ? 99.0 : 10.0 * Math.Log10(65025.0 / mse);
        }
        // 2영역 모드로 다시 하기 (2026-12-21): 모드 6 결과가 기준에서 PartWindowDb 안쪽으로 떨어진 그림만. 측정(한 스레드, 1MP 이상 전부):
        // HELLO 44dB 이상 21장 중 20장 통과, 압축 시간 +32%(블록 문턱 없이) / DD 202장 중 49장(나머지 범위에서는 0장).
        internal static bool PartRetry = true; internal static double PartWindowDb = 1.0; internal static long Bc7PartTried, Bc7PartWon, Bc7PartLost;
        private static bool CanRetryPart(Item job) { return PartRetry && !job.Bc7Part && SfNative.Bc7PartReady; }
        private static double Bc7SeLimit(Item job) { return 65025.0 * 65025.0 * ((double)Math.Max(1, job.VisPixels) * 4) / Math.Pow(10.0, Bc7Gate(job) / 10.0); }

        // 메인 스레드가 BC7 압축을 기다리는 동안 남은 줄 묶음을 같이 압축한다(작업 스레드 5개 + 메인). gate 를 쥔 채로 불러서, 쥔 채로 돌아온다.
        private static bool HelpCompress(Item it)
        {
            if (it.Abandoned || it.BlocksReady || it.Blocks == IntPtr.Zero || it.NextRow >= it.Rows) return false;
            IntPtr jpx = it.Pixels, jbl = it.Blocks; int r0 = it.NextRow, r1 = Math.Min(it.Rows, r0 + ChunkRows); it.NextRow = r1; it.InFlight++;
            Monitor.Exit(gate);
            try { RunChunk(it, jpx, jbl, r0, r1); Interlocked.Increment(ref Bc7MainChunks); }
            finally { Monitor.Enter(gate); }
            return true;
        }

        private static void Work()
        {
            try { WorkLoop(); }
            finally { NativeInflate.FreeThread(); TurboJpeg.FreeThread(); FreeBlobBuffer(); }   // 스레드마다 둔 libdeflate·libjpeg-turbo 해독기와 풀 자리
        }

        // 캐시 파일을 통째로 읽어 두는 자리(작업 스레드마다 하나, 끝날 때 놓는다)
        [ThreadStatic] private static unsafe byte* blobBuf; [ThreadStatic] private static long blobCap;
        private static unsafe void FreeBlobBuffer() { if (blobBuf != null) { SfNative.sf_cache_free(blobBuf); blobBuf = null; blobCap = 0; } }
        internal static bool NativeBlob = true; internal static long BlobNative;
#if AUTOTEST
        internal static bool BlobVerify = false; internal static int BlobChecked, BlobDiff;
        private static unsafe void CheckBlob(PersistentBlobCache cache, string key, byte* p, int len, IntPtr pixels, int count)
        {
            // 원래 길(관리 읽기 + 관리 풀기)로 한 번 더 만들어 바이트로 견준다
            bool same = cache.TryRead(key, out var b) && b.Length == len; if (same) fixed (byte* q = b) for (int i = 0; i < len && same; i++) same = q[i] == p[i];
            if (same && count > 0)
            {
                same = AssetDiskCache.UnpackBc7(b, out int w, out int h, out _, out _, out _, out _, out _, out int off, out int cnt, out int cpk) && cnt == count; int bs = cnt == (w / 4) * (h / 4) * 8 ? 8 : 16;
                if (same) { byte* d = (byte*)pixels; int o = 0; if (cpk == 0) { for (int i = 0; i < cnt && same; i++) same = b[off + i] == d[i]; }
                    else { int s = off, e = off + cpk; while (same && s < e) { int n = b[s++]; int l = n >= 128 ? bs : (n + 1) * bs, rep = n >= 128 ? n - 127 : 1; for (int k = 0; k < rep; k++) for (int i = 0; i < l && same; i++) same = o < cnt && b[s + i] == d[o++]; s += l; } same &= o == cnt; } }
            }
            Interlocked.Increment(ref BlobChecked); if (!same) Interlocked.Increment(ref BlobDiff);
        }
#endif

        private static unsafe void WorkLoop()
        {
            while (true)
            {
                Item it = null, job = null; int r0 = 0, r1 = 0; IntPtr jpx = IntPtr.Zero, jbl = IntPtr.Zero;   // 픽셀·결과 주소는 gate 안에서 받아 둔다
                lock (gate)
                {
                    while (true)
                    {
                        if (!running) return;
                        int ahead;
                        var cand = NextCompressJob(out ahead);
                        // 풀어 둔 양이 많으면 풀기는 멈추고(메인 스레드가 가져갈 때까지) 압축만 한다
                        bool canDecode = next < items.Count && pendingBytes <= (long)MaxPendingMB * 1048576;
                        if (cand != null && (cand.Urgent || ahead >= 2 || !canDecode))
                        {
                            job = cand; jpx = cand.Pixels; jbl = cand.Blocks; r0 = cand.NextRow; r1 = Math.Min(cand.Rows, r0 + ChunkRows); cand.NextRow = r1; cand.InFlight++;
                            break;
                        }
                        if (canDecode)
                        {
                            it = items[next++];
                            if (it.State != 0) { it = null; continue; }
                            it.State = 1;
                            break;
                        }
                        if (next >= items.Count && cand == null)
                        {
                            // 남은 풀기가 없고 압축 거리도 없다: 다른 스레드가 아직 푸는 중이면 그 압축을 도우러 기다리고, 아니면 끝
                            bool decoding = false;
                            for (int i = Math.Max(0, consumed); i < items.Count; i++) if (items[i].State == 1) { decoding = true; break; }
                            if (!decoding) return;
                        }
                        long iw = Stopwatch.GetTimestamp(); bool full = next < items.Count && !canDecode;
                        Monitor.Wait(gate, 100);
                        long id = Stopwatch.GetTimestamp() - iw; workerIdleTicks += id; if (full) workerFullTicks += id;
                    }
                }

                if (job != null) { RunChunk(job, jpx, jbl, r0, r1); continue; }

                var readCache=AssetDiskCache.Store;
                if(readCache!=null&&Bc7CacheRead&&fitPaths!=null&&!TexCompress.Planned&&SfNative.Bc7&&fitPaths.Contains(it.Path))
                {
                    try
                    {
                        byte[] blob;int cw,ch,cf,off,cnt,clw,clh,cpk;float cfac;bool cres;
                        string key = AssetDiskCache.Bc7Key(it.Path);
                        blob = earlyForWorkers?.TakeBc7(it.Path, readCache, key);
#if AUTOTEST
                        if (blob != null) Interlocked.Increment(ref earlyBc7Hits);
#endif
                        byte* bp = null; int bl = 0; bool nat = blob == null && NativeBlob && SfNative.CanBlob, rd;
                        if (nat) { rd = readCache.TryReadNative(key, ref blobBuf, ref blobCap, out bp, out bl); Interlocked.Increment(ref BlobNative); }
                        else rd = blob != null || readCache.TryRead(key, out blob);
                        fixed(byte* managed=blob)
                        {
                        if(!nat&&rd){bp=managed;bl=blob.Length;}
                        if(!rd)CacheSkip("miss",it.Path);else if(!AssetDiskCache.UnpackBc7(bp,bl,out cw,out ch,out cf,out cfac,out cres,out clw,out clh,out off,out cnt,out cpk))CacheSkip("unpack len="+bl,it.Path);
                        if(rd&&AssetDiskCache.UnpackBc7(bp,bl,out cw,out ch,out cf,out cfac,out cres,out clw,out clh,out off,out cnt,out cpk))
                        {
                            bool cbc1=cnt==(cw/4)*(ch/4)*8;
                            if(cnt==0&&FitLowGate&&bl!=AssetDiskCache.LowRejectBlob){}   // 같은 압축기 판의 45dB 미달도 낮춘 기준에서는 다시 압축
                            else if(cnt==0){it.Bc7Reject=true;Interlocked.Increment(ref AssetDiskCache.Bc7RejectHits);}
                            else if(cbc1&&!(Main.Config!=null&&Main.Config.ImageBc1Opaque&&SfNative.Bc1)){CacheSkip("bc1",it.Path);}
                            else if(!cres&&ResWanted||cfac<1f&&!ResWanted&&FitSide==0){CacheSkip("res cres="+cres+" want="+ResWanted+" fac="+cfac,it.Path);}
                            else if(clw>0&&!FitPad){CacheSkip("pad",it.Path);}   // 채운 결과인데 이번엔 채우지 않는 맵: 다시   // 해상도 고르기 설정과 다른 결과: 다시   // BC1 결과지만 지금은 BC1 을 쓰지 않음: 다시 압축
                            else
                            {
                                lock(gate)NoteFitLocked(cw,ch,false);
                                if(ResPad&&ResWanted&&FitPad&&FitSide==0&&cf!=PngDecoder.FormatARGB32&&AssetDiskCache.ResLevel(bp,bl)<2
                                    &&ResStale((int)Math.Round((clw>0?clw:cw)/cfac),(int)Math.Round((clh>0?clh:ch)/cfac),cfac))
                                {
                                    // 이번에는 있는 것을 쓰고, 맵을 연 뒤 뒤에서 다시 골라 다음 열기부터 쓴다
                                    var again=it.Path+"|0!";lock(bgGate)if(bgQueued.Add(again)){bgQueue.Enqueue(again);ResRefreshQueued++;}
                                }
                                IntPtr pointer=PixelPool.Alloc(cnt);
                                try
                                {
                                    if(cpk>0){if(!AssetDiskCache.UnRle(bp+off,cpk,(byte*)pointer,cnt,cbc1?8:16))throw new InvalidDataException("rle");}
                                    else if(nat)SfNative.sf_unrle(bp+off,cnt,(byte*)pointer,cnt,0);else Marshal.Copy(blob,off,pointer,cnt);
#if AUTOTEST
                                    if(BlobVerify&&nat)CheckBlob(readCache,key,bp,bl,pointer,cnt);
#endif
                                }
                                catch{PixelPool.Free(pointer);throw;}
                                lock(gate)
                                {
                                    if(!running||it.State!=1||it.Index<consumed)PixelPool.Free(pointer);
                                    else
                                    {
                                        it.Width=cw;it.Height=ch;it.Format=cf;it.Factor=cfac;it.LogicalW=clw;it.LogicalH=clh;it.OrigW=cfac<1f?(int)Math.Round((clw>0?clw:cw)/cfac):0;it.OrigH=cfac<1f?(int)Math.Round((clh>0?clh:ch)/cfac):0;it.ResChecked=cres;it.Bc7=true;it.Bc1=cbc1;
                                        it.Blocks=pointer;it.BlockSize=cnt;it.BlocksReady=true;it.CachedBlocks=true;
                                        it.State=2;pendingBytes+=cnt;Interlocked.Increment(ref AssetDiskCache.Bc7Hits);Bc7Planned++;Bc7Cached++;
                                    }
                                    Monitor.PulseAll(gate);
                                }
                                continue;
                            }
                        }
                        }
                    }
                    catch{}
                }
                if(readCache!=null&&TexCompress.Planned)
                {
                    try
                    {
                        it.DiskKey=AssetDiskCache.ImageKey(it.Path,sideNow);
                        byte[] blob,cachedData;int cw,ch,cf,cachedOffset;float factor0;bool dxt5;
                        if(readCache.TryRead(it.DiskKey,out blob)&&AssetDiskCache.UnpackDxt(blob,out cw,out ch,out cf,out factor0,out dxt5,out cachedData,out cachedOffset)
                            &&it.DiskKey==AssetDiskCache.ImageKey(it.Path,sideNow))
                        {
                            int cachedLength=cachedData.Length-cachedOffset;IntPtr pointer=PixelPool.Alloc(cachedLength);
                            try{Marshal.Copy(cachedData,cachedOffset,pointer,cachedLength);}catch{PixelPool.Free(pointer);throw;}
                            lock(gate)
                            {
                                if(!running||it.State!=1||it.Index<consumed)PixelPool.Free(pointer);
                                else
                                {
                                    it.Width=cw;it.Height=ch;it.Format=cf;it.Factor=factor0;it.Dxt5=dxt5;
                                    it.Blocks=pointer;it.BlockSize=cachedLength;it.BlocksReady=true;it.CachedBlocks=true;
                                    it.State=2;pendingBytes+=cachedLength;Interlocked.Increment(ref AssetDiskCache.DxtHits);
                                }
                                Monitor.PulseAll(gate);
                            }
                            continue;
                        }
                    }catch{it.DiskKey=null;}
                }
                long offloadLength = 0, offloadTicks = 0;
                bool recordOffload = ImageOffload.RecordingEnabled && !TexCompress.Planned;
                bool decodeExtra = ExtraFormats;
                int decodeSide = sideNow;
                if (fitPaths != null && FitRejectSide > 0 && (it.Bc7Reject || FitAllPlanned && !fitPaths.Contains(it.Path)) && (decodeSide <= 0 || decodeSide > FitRejectSide)) decodeSide = FitRejectSide;
                bool ok = false;
                DecodedImage decoded = default;
                try
                {
                    if (recordOffload) { var info = new FileInfo(it.Path); offloadLength = info.Length; offloadTicks = info.LastWriteTimeUtc.Ticks; }
                    var speculation = earlyForWorkers;
                    ok = speculation != null && !TexCompress.Planned && speculation.TakeDecode(it.Path, decodeSide, maxTexture, decodeExtra, out decoded);
#if AUTOTEST
                    if (ok) Interlocked.Increment(ref earlyDecodeHits);
#endif
                    if (!ok) ok = DecodeFile(it.Path, ref fileBuf, decodeSide, maxTexture, decodeExtra, out decoded, true);
                    if (ok && decoded.Factor < 1f)
                    {
                        Interlocked.Increment(ref shrunkCount);
                        Interlocked.Add(ref savedBytes, decoded.OriginalBytes - (long)decoded.Width * decoded.Height * 4);
                    }
                }
                catch { ok = false; }
                int w = decoded.Width, h = decoded.Height, f = decoded.Format, ow = decoded.OrigW, oh = decoded.OrigH;
                IntPtr px = decoded.Pixels;
                long size = decoded.Size;
                bool extra = decoded.Extra, jpg = decoded.Jpg;
                float factor = decoded.Factor;

                bool compress = ok && TexCompress.Planned && w % 4 == 0 && h % 4 == 0 && (f == PngDecoder.FormatRGBA32 || f == PngDecoder.FormatARGB32 || f == PngDecoder.FormatRGB24);
                // 내려놓기 기록(그림 전체의 해시)은 원본 픽셀로 남는 그림에만 쓰인다. 압축될 그림(PLUM 4,068장 중 3,080장)까지 해시하지 않도록 판단 뒤로 미룬다
                bool wantRecord = recordOffload && ImageOffload.RecordingEnabled && ok && !compress && !jpg && f == PngDecoder.FormatRGBA32
                    && it.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
                IntPtr decodedPx = px;
                bool d5 = f != PngDecoder.FormatRGB24;
                long bsize = compress ? DxtEncoder.BlocksSize(w, h, d5) : 0;
                bool bc7 = !compress && ok && fitPaths != null && (factor >= 1f && (w % 4 == 0 && h % 4 == 0 || FitPad) && (FitSide == 0 || Math.Max(w, h) <= FitSide) || FitSide > 0 && factor < 1f && w % 4 == 0 && h % 4 == 0) && SfNative.Bc7
                    && (f == PngDecoder.FormatRGBA32 || f == PngDecoder.FormatARGB32 || f == PngDecoder.FormatRGB24) && !it.Bc7Reject && fitPaths.Contains(it.Path);
                bool bc1, resChecked; int padW, padH; long visPx;
                PlanFit(it.Path, f, ref px, ref w, ref h, ref size, ref factor, ref bc7, ref compress, ref bsize, out bc1, out resChecked, out padW, out padH, out visPx);
                IntPtr blocks = IntPtr.Zero;
                if (compress) { try { blocks = PixelPool.Alloc((IntPtr)bsize); } catch { blocks = IntPtr.Zero; bsize = 0; } }
                if (wantRecord && px == decodedPx)   // 줄이거나 채운 그림은 원래 크기로 되돌릴 수 없어 기록하지 않는다
                {
                    it.HashLength = offloadLength; it.HashTicks = offloadTicks; it.HashSide = decodeSide; it.HashExtra = decodeExtra;
                    if (blocks == IntPtr.Zero) it.Offload = RecordOf(it, px, size, w, h); else it.HashWant = true;
                }
                ulong[] cells = null;
                ShapeCellsCpu.OpaqueInfo opaque = null;
                long tc0 = Stopwatch.GetTimestamp();
                if (ok) { try { cells = ShapeCellsCpu.Compute(px, w, h, f, out opaque); } catch { cells = null; opaque = null; } }
                Interlocked.Add(ref wCellsTicks, Stopwatch.GetTimestamp() - tc0);
                lock (gate)
                {
                    if (!running || it.State != 1 || it.Index < consumed)   // 게임이 이미 지나간 것
                    {
                        if (px != IntPtr.Zero) PixelPool.Free(px);
                        if (blocks != IntPtr.Zero) PixelPool.Free(blocks);
                    }
                    else if (ok)
                    {
                        it.Width = w; it.Height = h; it.Format = f; it.Pixels = px; it.Size = size; it.Factor = factor; it.LogicalW = padW; it.LogicalH = padH; it.OrigW = factor < 1f ? (ow > 0 ? ow : (int)Math.Round((padW > 0 ? padW : w) / factor)) : 0; it.OrigH = factor < 1f ? (oh > 0 ? oh : (int)Math.Round((padH > 0 ? padH : h) / factor)) : 0; it.Extra = extra; it.Jpg = jpg; it.Cells = cells;
                        it.Opaque = opaque;
                        if (blocks != IntPtr.Zero)
                        {
                            it.Blocks = blocks; it.BlockSize = bsize; it.Dxt5 = d5; it.Bc7 = bc7; it.Bc1 = bc1; it.ResChecked = resChecked; it.VisPixels = visPx; it.Layout = f == PngDecoder.FormatARGB32 ? 1 : f == PngDecoder.FormatRGB24 ? 2 : 0;
                            it.Rows = h / 4; it.NextRow = 0; it.DoneRows = 0;
                        }
                        it.State = 2;
                        pendingBytes += size + bsize;
                    }
                    else { it.State = 3; if (blocks != IntPtr.Zero) PixelPool.Free(blocks); }
                    Monitor.PulseAll(gate);
                }
            }
        }
        // 압축 판단(맵 열 때 작업 스레드와 뒤에서 캐시 만들기가 같이 쓴다): 해상도 고르기 -> 4의 배수 채우기 -> 보이는 픽셀 -> BC1 후보 -> 미리 맛보기.
        // px/w/h/size/factor 는 줄이거나 채우면 바뀐다. bc7=false 가 되면 압축하지 않는다(미리 맛보기로 화질 미달이 확실할 때는 캐시에 표시를 남긴다).
        private static void PlanFit(string path, int f, ref IntPtr px, ref int w, ref int h, ref long size, ref float factor, ref bool bc7, ref bool compress, ref long bsize,
            out bool bc1, out bool resChecked, out int padW, out int padH, out long visPx)
        {
            // 해상도 고르기를 원하는 설정에서 내린 결과면 그 형식에 해당이 없어도(ARGB32 등) 확인한 것으로 적는다.
            // 아니면 캐시를 읽을 때 "설정과 다른 결과"로 보고 열 때마다 다시 압축했다(12-13 DD 12장·PLUM 38장).
            resChecked = ResWanted; long tRes0 = Stopwatch.GetTimestamp();
            if (bc7 && ResWanted && (f == PngDecoder.FormatRGBA32 || f == PngDecoder.FormatRGB24))
            {
                // 해상도 고르기: 1/4, 1/2 로 줄였다 GPU 처럼 늘린 화질이 FitDownPsnr 이상이면 줄인 것을 BC7 로(원래 흐린 그림). 줄인 크기도 4의 배수일 때만
                resChecked = true;
                int bppR = f == PngDecoder.FormatRGB24 ? 3 : 4;
                foreach (int k in ResSteps)
                {
                    // 줄인 크기가 4의 배수가 아니면 줄인 뒤 채운다(아래 채우기). 예전에는 아예 재 보지 않아 Exit 의 흐린 배경 8304x5588 이 원래 크기로 남았고
                    // 여섯 번 그리는 데 GPU 1ms(2048x1378 은 0.07ms)를 썼다(12-22).
                    if (w % k != 0 || h % k != 0 || (w % (4 * k) != 0 || h % (4 * k) != 0) && !(FitPad && ResPad)) continue;
                    // 빠른 거르기: 타일 표본(약 4%)만 줄였다 늘려 보고 확실히 떨어지면 실제로 줄여 보지 않는다(Windflower 해상도 고르기 18.7초의 대부분)
                    if (SfNative.ResProbeReady) { double pq; unsafe { pq = SfNative.ResProbe((byte*)px, w, h, bppR, k, 160); } if (pq >= 0 && pq < FitDownPsnr - ResProbeMargin) { Interlocked.Increment(ref ResProbeSkips); continue; } }
                    int sw = w / k, sh = h / k; IntPtr sp = IntPtr.Zero;
                    try
                    {
                        sp = PixelPool.Alloc((IntPtr)((long)sw * sh * bppR));
                        bool okd; double pr = 0;
                        unsafe { okd = SfNative.Downscale((byte*)px, w, h, bppR, (byte*)sp, sw, sh); if (okd) pr = SfNative.UpsamplePsnr((byte*)px, w, h, bppR, (byte*)sp, sw, sh, 4); }
                        if (okd && pr >= FitDownPsnr)
                        {
                            Interlocked.Add(ref ResSavedBytes, (long)w * h - (long)sw * sh);
                            PixelPool.Free(px); px = sp; sp = IntPtr.Zero; w = sw; h = sh; size = (long)sw * sh * bppR; factor = factor / k;   // 이미 줄인 그림(FitSide)이면 그 비율에 곱한다
                            if (k == 4) Interlocked.Increment(ref ResQuarter); else Interlocked.Increment(ref ResHalf);
                            break;
                        }
                    }
                    catch { }
                    finally { if (sp != IntPtr.Zero) PixelPool.Free(sp); }
                }
            }
            Interlocked.Add(ref tkRes, Stopwatch.GetTimestamp() - tRes0); long tPad0 = Stopwatch.GetTimestamp();
            padW = 0; padH = 0;
            if (planAgain && factor >= 1f) { bc7 = false; bc1 = false; visPx = 0; return; }   // 다시 보기: 줄일 수 없으면 있는 캐시를 그대로 쓴다
            if (bc7 && (w % 4 != 0 || h % 4 != 0))
            {
                // 4의 배수로 채운다: 오른쪽 열·위쪽 줄(메모리 끝)을 가장자리 픽셀로. 스프라이트는 원래 크기 영역만 쓴다(RectTexW)
                int bppP = f == PngDecoder.FormatRGB24 ? 3 : 4, W4 = (w + 3) / 4 * 4, H4 = (h + 3) / 4 * 4; IntPtr np = IntPtr.Zero;
                try
                {
                    np = PixelPool.Alloc((IntPtr)((long)W4 * H4 * bppP));
                    unsafe
                    {
                        byte* s0 = (byte*)px, d0 = (byte*)np; long srow = (long)w * bppP, drow = (long)W4 * bppP;
                        for (int y = 0; y < H4; y++)
                        {
                            byte* sr = s0 + Math.Min(y, h - 1) * srow, dr = d0 + y * drow;
                            Buffer.MemoryCopy(sr, dr, drow, srow);
                            for (int x = w; x < W4; x++) for (int c = 0; c < bppP; c++) dr[x * bppP + c] = sr[(w - 1) * bppP + c];
                        }
                    }
                    PixelPool.Free(px); px = np; np = IntPtr.Zero; padW = w; padH = h; w = W4; h = H4; size = (long)W4 * H4 * bppP;
                    Interlocked.Increment(ref PadCount);
                }
                catch { bc7 = false; }
                finally { if (np != IntPtr.Zero) PixelPool.Free(np); }
            }
            if (bc7) { compress = true; bsize = (long)(w / 4) * (h / 4) * 16; Interlocked.Increment(ref Bc7Planned); }
            Interlocked.Add(ref tkPad, Stopwatch.GetTimestamp() - tPad0);
            visPx = (long)w * h;
            if (bc7 && f != PngDecoder.FormatRGB24 && SfNative.AlphaCountReady) { try { unsafe { visPx = SfNative.AlphaCount((byte*)px, w, h, f == PngDecoder.FormatARGB32 ? 0 : 3); } } catch { visPx = (long)w * h; } }
            bc1 = false;
            if (bc7 && Main.Config != null && Main.Config.ImageBc1Opaque && SfNative.Bc1)
            {
                // 불투명(RGB, 또는 알파가 모두 255)이면 BC1(블록 8바이트). 화질이 Bc1MinPsnr 미만이면 압축 뒤 BC7 로 다시 한다
                try { unsafe { bc1 = f == PngDecoder.FormatRGB24 || SfNative.AlphaMin((byte*)px, w, h, f == PngDecoder.FormatARGB32 ? 0 : 3) == 255; } } catch { bc1 = false; }
                if (bc1) bsize = (long)(w / 4) * (h / 4) * 8;
            }
            // 미리 맛보기: 블록 줄 ProbeStep 개마다 하나만 압축해 화질을 어림한다. 기준보다 확실히 낮으면 전체 압축을 하지 않고(DD: 1,694장을 끝까지 압축하고 버렸다),
            // BC1 이 기준에 못 미칠 것 같으면 처음부터 BC7 로(BC1 미달 뒤 BC7 다시 압축 267장).
            long tPr0 = Stopwatch.GetTimestamp();
            if (bc7 && ProbeEnabled && h >= 4 * ProbeStep)
            {
                try
                {
                    int lay = f == PngDecoder.FormatARGB32 ? 1 : f == PngDecoder.FormatRGB24 ? 2 : 0, bppQ = f == PngDecoder.FormatRGB24 ? 3 : 4, bwQ = w / 4;
                    var tmp = new byte[bwQ * 16]; long se = 0, vis = 0; double m1 = 0; int n1 = 0;
                    unsafe
                    {
                        fixed (byte* tp = tmp)
                            for (int by = ProbeStep / 2; by < h / 4; by += ProbeStep)
                            {
                                byte* row = (byte*)px + (long)by * 4 * w * bppQ;
                                se += SfNative.Bc7EncodeRows(row, w, 4, lay, tp, 0, 1);
                                vis += lay == 2 ? (long)w * 4 : SfNative.AlphaCount(row, w, 4, lay == 1 ? 0 : 3);
                                if (bc1) { SfNative.EncodeRows(row, w, 4, lay, false, tp, 0, 1); double p1 = SfNative.Dxt1Psnr(row, w, 4, lay, tp); m1 += 65025.0 / Math.Pow(10, p1 / 10.0); n1++; }
                            }
                    }
                    bool lowNow; double gateDb; lock (gate) { lowNow = FitLowGate; gateDb = GateFor(w, h); }
                    if (vis > 0 && se > 0)
                    {
                        double est = 10.0 * Math.Log10(65025.0 / (se / 65025.0 / (vis * 4.0)));
                        if (est < gateDb - ProbeMargin)
                        {
                            bc7 = false; bc1 = false; compress = false; bsize = 0; Interlocked.Increment(ref ProbeRejects);
                            lock (gate) { Bc7Rejected++; NoteFitLocked(w, h, true); }
                            var pc = AssetDiskCache.Store;
                            if (pc != null) try { string rk = AssetDiskCache.Bc7Key(path); byte[] rb = AssetDiskCache.PackBc7Reject(w, h, f, lowNow); if (!CacheWriter.Bytes(pc, rk, rb) && pc.Write(rk, rb)) Interlocked.Increment(ref AssetDiskCache.Bc7Writes); } catch { }
                        }
                    }
                    if (bc1 && n1 > 0 && 10.0 * Math.Log10(65025.0 / (m1 / n1)) < Bc1MinPsnr - ProbeMargin / 3) { bc1 = false; bsize = (long)(w / 4) * (h / 4) * 16; Interlocked.Increment(ref ProbeBc1Skips); }
                }
                catch { }
            }
            Interlocked.Add(ref tkProbe, Stopwatch.GetTimestamp() - tPr0);
        }

        // ── 뒤에서 BC7 캐시 만들기 ─────────────────────────────────────
        // 캐시가 없는 그림이 많은 맵을 처음 열 때는 압축을 기다리지 않고 원래 방식으로 연다(첫 열기가 압축 끔과 같다).
        // 맵이 열린 뒤 낮은 우선순위 스레드가 그 그림들을 압축해 캐시에 남기고(곡 재생·다른 맵 열기 중에는 쉰다), 다음 열기부터 압축된 그림을 바로 읽는다.
        // GPU 장식이 켜진 맵: 압축하면 같은 크기 그림이 BC7·BC1·원본으로 갈려 GPU 장식 배열(종류 4개, 직접 48장 한도)이 깨진다(Arche 670 -> 618 FPS).
        // 이런 맵은 원래 VRAM 이 넉넉했다. 한 번 켜진 맵을 기억해 두고 다음부터 압축하지 않는다.
        // 맵마다 상태(Config.GpuDecoMaps 줄: 경로\t값): 1 = GPU 장식 켜짐(압축 안 함), 0 = 압축한 판에서 GPU 장식이 배열 문제로 실패(다음 한 번 압축 없이 시험),
        // -1 = 압축 없이도 GPU 장식이 실패(압축과 무관 -> 압축함). Windflower·HELLO 는 원래부터 배열 문제로 실패하는 맵이라 압축을 탓하면 안 된다.
        private static Dictionary<string, int> GpuMaps()
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); var s = Main.Config != null ? Main.Config.GpuDecoMaps : null;
            if (string.IsNullOrEmpty(s)) return d;
            foreach (var line in s.Split('\n')) { int t = line.LastIndexOf('\t'); int v; if (t > 0 && int.TryParse(line.Substring(t + 1).Trim(), out v)) d[line.Substring(0, t)] = v; else if (line.Trim().Length > 0) d[line.Trim()] = 1; }
            return d;
        }
        private static void SetGpuMap(string level, int v, string why)
        {
            if (string.IsNullOrEmpty(level) || Main.Config == null) return; var d = GpuMaps(); int old; if (d.TryGetValue(level, out old) && old == v) return;
            d[level] = v; var sb = new System.Text.StringBuilder(); foreach (var kv in d) sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
            Main.Config.GpuDecoMaps = sb.ToString(); SettingsStore.Later();
            if (Main.Config.ImageFitBc7 || Main.Config.ImageBc7All) Lg.I("[이미지] " + why);
        }
        internal static bool IsGpuDecoMap(string level) { int v; return !string.IsNullOrEmpty(level) && GpuMaps().TryGetValue(level, out v) && v >= 0; }
        internal static int? GpuMapState(string level) => !string.IsNullOrEmpty(level) && GpuMaps().TryGetValue(level, out int value) ? value : (int?)null;
        internal static void NoteGpuDecoMap(string level) { SetGpuMap(level, 1, "GPU 장식이 켜진 맵으로 기억: 다음부터 VRAM 압축 안 함"); }
        // 이 맵에서는 GPU 장식이 이득이 없어 쓰지 않는다: 압축을 막던 기록(1·0)이 있으면 풀어 다음 열기부터 다른 맵처럼 VRAM 압축을 한다
        internal static void NoteGpuDecoUseless(string level) { int v; if (!string.IsNullOrEmpty(level) && GpuMaps().TryGetValue(level, out v) && v >= 0) SetGpuMap(level, -1, "GPU 장식을 쓰지 않는 맵: 다음 열기부터 VRAM 압축"); }
        // GPU 장식이 실패했을 때(배열 문제면 coverage=true). 이번 열기에 압축을 썼는지에 따라 의심/무관으로
        internal static void NoteGpuDecoSkip(string level, bool coverage)
        {
            if (string.IsNullOrEmpty(level)) return; int v; bool has = GpuMaps().TryGetValue(level, out v);
            if (!coverage || !string.Equals(level, VramGuard.Level, StringComparison.OrdinalIgnoreCase)) return;
            if (FitActive && !has) SetGpuMap(level, 0, "압축한 판에서 GPU 장식이 텍스처 배열 문제로 꺼짐: 다음 한 번 압축 없이 열어 본다");
            else if (has && v == 0 && !FitActive) SetGpuMap(level, -1, "압축 없이도 GPU 장식이 꺼지는 맵: 다음부터 다시 압축");
        }
        internal static bool DeferEnabled = true; internal static double DeferMissRatio = 0.05;
        private static readonly object bgGate = new object();
        private static readonly Queue<string> bgQueue = new Queue<string>(); private static readonly HashSet<string> bgQueued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static Thread[] bgThreads = new Thread[0]; private static volatile bool bgStop; private static long bgVerify; internal static long BgVerifyOk, BgVerifyBad;
        internal static long BgDone, BgKept, BgRejected, BgErrors, BgSkipped, bgWaitTicks, bgSongWaitTicks, bgWorkTicks; private static long bgStartTicks;
        internal static int BgPending { get { lock (bgGate) return bgQueue.Count; } }
        // 계획한 그림 중 캐시 없는 것이 DeferMissRatio 를 넘으면 미루고 true(이번 열기는 원래 규칙)
        private static bool Defer(HashSet<string> plan, string info, ref string why, List<KeyValuePair<string, long>> sizes = null, double freeMB = 0)
        {
            if (!DeferEnabled || AssetDiskCache.Store == null) return false;
            bool fast = Main.Config?.LoadRPredict == true;
            var miss = new List<string>();
            foreach (var p in plan)
            {
                bool usable = HasUsableBc7ForPlan(p, fast);
#if AUTOTEST
                if (LoadRAudit.Check)
                {
                    bool other = HasUsableBc7ForPlan(p, !fast);
                    LoadRAudit.Cache(usable == other);
                    if (fast) usable = other;
                }
#endif
                if (!usable) miss.Add(p);
            }
            if (miss.Count <= plan.Count * DeferMissRatio) return false;
            if (sizes != null && Tight(miss.Count, sizes, freeMB)) return false;   // 미루지 않고 이번 열기에서 모두 압축
            lock (bgGate) foreach (var p in miss) { var q = p + "|" + FitSide; if (bgQueued.Add(q)) bgQueue.Enqueue(q); }
            FitNote = string.Format("VRAM 압축: 캐시 없는 그림 {0}/{1}장은 맵을 연 뒤 뒤에서 압축(이번 열기는 원래 방식, 다음 열기부터 압축)", miss.Count, plan.Count);
            why = info + ", " + FitNote; fitPaths = null;
            return true;
        }
        // 캐시 없이 여는 첫 판을 원래 방식으로 열면 그림이 압축 없이(RGBA) 모두 메모리에 올라간다. 12-20 PLUM MEGAMIX(원본 27GB): 커밋이 24~28GB 늘어
        // RAM 24GB PC 에서 남은 커밋 4~7GB 까지 떨어졌다. 메모리가 모자랄 것 같으면 미루지 않고 이번 열기에서 모두 압축한다.
        // 모자란 만큼만 큰 그림부터 압축하는 것도 재 봤다(PLUM 빈 캐시 각 1판): 열기 32초·남은 커밋 8GB, 모두 압축은 36초·13GB 에 다음 열기 캐시까지 끝나 모두 쪽을 쓴다.
        // 압축 없이는 비어 있는 VRAM 에 다 안 들어가는 맵도 미루지 않는다. 빈 캐시 첫 판, 곡 끝까지 각 2판(12-20): Windflower 긴 프레임 6·5 -> 0·0개(168.8·289.0초 36~51ms 사라짐),
        // DD 50·53 -> 11·15개(5~8초에 20~29ms 이어지던 것 사라짐). 열기는 Windflower 11.8 -> 18.0초, DD 19.2 -> 21.7초.
        internal static string TightNote = ""; internal static double TightPhysMB = -1, TightCommitMB = -1;   // 자동 시험 fitmem: 남은 메모리를 이 값으로 본다
        private const double TightPhysKeepMB = 4096, TightCommitKeepMB = 8192;
        private static bool Tight(int miss, List<KeyValuePair<string, long>> sizes, double freeMB)
        {
            if (!MemoryBudget.Available(out double phys, out double commit)) return false;
            if (TightPhysMB >= 999999) return false;   // 시험: 예전처럼 언제나 미룸
            if (TightPhysMB >= 0) phys = TightPhysMB;
            if (TightCommitMB >= 0) commit = TightCommitMB;
            double room = Math.Min(phys - TightPhysKeepMB + Math.Max(0, freeMB), commit - TightCommitKeepMB);
            var dims = new List<long>(sizes.Count); foreach (var kv in sizes) dims.Add(kv.Value);
            double raw = SizeAt(dims, PredictSide);
            bool vram = raw > Math.Max(0, freeMB);
            if (!vram && raw <= room) return false;
            TightNote = string.Format(", 캐시 없는 그림 {0}장도 이번 열기에서 바로 압축(압축 없이는 약 {1:F0}MB: {2})", miss, raw, raw > room ? string.Format("남은 메모리 {0:F0}MB·커밋 {1:F0}MB 로 모자람", phys, commit) : "비어 있는 VRAM 에 다 안 들어감");
            return true;
        }
        private static void BgStart()
        {
            lock (bgGate)
            {
                if (bgQueue.Count == 0 || bgThreads.Length > 0 && Array.Exists(bgThreads, t => t != null && t.IsAlive)) return;
                bgActive = true; bgStop = false; BgDone = BgKept = BgRejected = BgErrors = BgSkipped = 0; bgStartTicks = Stopwatch.GetTimestamp();
                int n = Math.Max(1, Math.Min(3, Environment.ProcessorCount - 3));
                bgThreads = new Thread[n];
                for (int i = 0; i < n; i++) { var t = new Thread(BgLoop) { IsBackground = true, Priority = System.Threading.ThreadPriority.Normal, Name = "SF BC7 캐시" }; bgThreads[i] = t; t.Start(); }
                Lg.I("[이미지] 뒤에서 BC7 캐시 만들기 시작: " + bgQueue.Count + "장, 스레드 " + n + "개(곡 재생 중에는 쉼)");
            }
        }
        internal static void BgStop()
        {
            bgStop = true; Thread[] ts; lock (bgGate) { ts = bgThreads; bgThreads = new Thread[0]; bgQueue.Clear(); bgQueued.Clear(); }
            foreach (var t in ts) try { t.Join(2000); } catch { }
        }
        // 쉬는 조건: 맵을 여는 중이거나, 곡 시간이 실제로 흐르는 중(키를 누르기 전 대기 화면·죽은 뒤·일시정지에서는 일한다)
        private static volatile bool bgActive; private static long songMovingUntil;
        internal static void BgTick()
        {
            if (!bgActive) return;
            // 키를 누르기 전 대기 화면에서도 곡 시계는 흐른다(12-11: 곡 위치 34.8초, 타일 0). 첫 타일을 지난 뒤 재생 중일 때만 쉰다
            var ctrl = scrController.instance; int seq = ctrl != null ? ctrl.currentSeqID : 0;
            if (Hitch.Playing && seq > 0) Interlocked.Exchange(ref songMovingUntil, Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2);
            loadingNow = PerfOverlay.IsLoadingNow;
        }
        private static volatile bool loadingNow;
        internal static bool SongMoving { get { return Stopwatch.GetTimestamp() < Interlocked.Read(ref songMovingUntil); } }
        private static bool BgIdleWait()
        {
            long t0 = Stopwatch.GetTimestamp(); bool song = false;
            while (!bgStop)
            {
                bool moving = Stopwatch.GetTimestamp() < Interlocked.Read(ref songMovingUntil);
                if (!running && !moving && !loadingNow) break;   // 맵 열기 뒷부분(장식·타일 메시 만들기)과도 겹치지 않게
                if (moving) song = true;
                Thread.Sleep(200);
            }
            long dt = Stopwatch.GetTimestamp() - t0; Interlocked.Add(ref bgWaitTicks, dt); if (song) Interlocked.Add(ref bgSongWaitTicks, dt);
            return !bgStop;
        }
        [ThreadStatic] private static byte[] bgBuf;
        private static void BgLoop()
        {
            try
            {
                while (BgIdleWait())
                {
                    string path; lock (bgGate) { if (bgQueue.Count == 0) break; path = bgQueue.Dequeue(); }
                    long tw = Stopwatch.GetTimestamp();
                    bool again = path.EndsWith("!"); string full = path; if (again) path = path.Substring(0, path.Length - 1);
                    int bar = path.LastIndexOf('|'); int qSide = 0; string qPath = path; if (bar > 0) { int.TryParse(path.Substring(bar + 1), out qSide); qPath = path.Substring(0, bar); }
                    AssetDiskCache.ThreadSide = qSide + 1;
                    try { BgBuild(qPath, qSide, again); } catch (Exception ex) { if (Interlocked.Increment(ref BgErrors) <= 3) Lg.I("[이미지] 뒤에서 압축 실패: " + Path.GetFileName(qPath) + " - " + ex.GetType().Name + ": " + ex.Message); }
                    finally { AssetDiskCache.ThreadSide = 0; }
                    Interlocked.Add(ref bgWorkTicks, Stopwatch.GetTimestamp() - tw);
                    long dn = Interlocked.Increment(ref BgDone); if (dn % 25 == 0) Lg.I(string.Format("[이미지] 뒤에서 압축 {0}장(압축 {1}, 미달 {2}, 건너뜀 {3}, 실패 {4}), {5:F1}초 (스레드 합: 일 {6:F1}초, 기다림 {7:F1}초 그중 곡 진행 {8:F1}초)", dn, BgKept, BgRejected, BgSkipped, BgErrors, (Stopwatch.GetTimestamp() - bgStartTicks) / (double)Stopwatch.Frequency, bgWorkTicks / (double)Stopwatch.Frequency, bgWaitTicks / (double)Stopwatch.Frequency, bgSongWaitTicks / (double)Stopwatch.Frequency));
                    lock (bgGate) bgQueued.Remove(full);
                }
            }
            finally
            {
                NativeInflate.FreeThread(); TurboJpeg.FreeThread();
                lock (bgGate)
                    if (bgQueue.Count == 0 && Array.TrueForAll(bgThreads, t => t == null || t == Thread.CurrentThread || !t.IsAlive) && (bgActive = false) == false)
                        Lg.I(string.Format("[이미지] 뒤에서 BC7 캐시 만들기 끝: {0}장(압축 {1}, 화질 미달 {2}, 건너뜀 {4}, 실패 {5}), {3:F1}초, 줄여 쓰기 대조 맞음 {6} 틀림 {7}", BgDone, BgKept, BgRejected, (Stopwatch.GetTimestamp() - bgStartTicks) / (double)Stopwatch.Frequency, BgSkipped, BgErrors, BgVerifyOk, BgVerifyBad));
            }
        }
        // 다시 본 결과가 예전과 같으면(줄일 수 없거나 화질 미달) 블록은 그대로 두고 "모두 해 봄"만 적는다.
        [ThreadStatic] private static bool planAgain;
        private static void KeepOld(string path, byte[] old)
        {
            if (AssetDiskCache.ResLevel(old) != 1) return;
            AssetDiskCache.SetResLevel(old, 2); AssetDiskCache.Store?.Write(AssetDiskCache.Bc7Key(path), old);
        }
        private static unsafe void BgBuild(string path, int side, bool again = false)
        {
            var cache = AssetDiskCache.Store; if (cache == null || !SfNative.Bc7 || !again && HasUsableBc7(path)) return;
            byte[] old = null;
            if (again) { if (!cache.TryRead(AssetDiskCache.Bc7Key(path), out old) || AssetDiskCache.ResLevel(old) != 1) return; Interlocked.Increment(ref ResRefreshDone); }
            int len = ReadInto(path, ref bgBuf);
            int w = 0, h = 0, f = 0, ow = 0, oh = 0; IntPtr px = IntPtr.Zero; long size = 0; bool ok, extra = false; float factor = 1f;
            if (TurboJpeg.IsJpg(bgBuf, len)) { f = PngDecoder.FormatRGB24; ok = TurboJpeg.TryDecode(bgBuf, len, maxTexture, out w, out h, out px, out size); }
            else ok = len > 0 && PngDecoder.TryDecode(bgBuf, len, ExtraFormats, side, out w, out h, out f, out px, out size, out extra, out factor, out ow, out oh);
            if (!ok || px == IntPtr.Zero) { if (px != IntPtr.Zero) PixelPool.Free(px); return; }
            IntPtr blocks = IntPtr.Zero;
            try
            {
                if (side > 0 && Math.Max(w, h) > side) { Interlocked.Increment(ref BgSkipped); return; }   // JPG 등 줄이지 못한 큰 그림
                bool bc7 = (factor >= 1f && (w % 4 == 0 && h % 4 == 0 || FitPad) || side > 0 && factor < 1f && w % 4 == 0 && h % 4 == 0) && (f == PngDecoder.FormatRGBA32 || f == PngDecoder.FormatARGB32 || f == PngDecoder.FormatRGB24);
                bool compress = false; long bsize = 0;
                bool bc1, resChecked; int padW, padH; long visPx;
                planAgain = again;
                try { PlanFit(path, f, ref px, ref w, ref h, ref size, ref factor, ref bc7, ref compress, ref bsize, out bc1, out resChecked, out padW, out padH, out visPx); }
                finally { planAgain = false; }
                if (again && (!bc7 || !compress)) { KeepOld(path, old); return; }
                if (!bc7 || !compress)
                {
                    // 대상 아님(줄인 뒤 4의 배수 아님 등): 미달 표시를 남겨 다음 열기에서 '캐시 없음'으로 세지 않는다(세면 5% 넘는 맵은 늘 원래 방식으로 열림).
                    // 미리 맛보기 미달은 PlanFit 이 이미 표시를 남겼다.
                    if (!AssetDiskCache.HasBc7(path)) try { if (cache.Write(AssetDiskCache.Bc7Key(path), AssetDiskCache.PackBc7Reject(Math.Max(4, (w + 3) / 4 * 4), Math.Max(4, (h + 3) / 4 * 4), f, FitLowGate))) Interlocked.Increment(ref AssetDiskCache.Bc7Writes); } catch { }
                    Interlocked.Increment(ref BgSkipped); return;
                }
                int layout = f == PngDecoder.FormatARGB32 ? 1 : f == PngDecoder.FormatRGB24 ? 2 : 0, rows = h / 4, bw = w / 4;
                blocks = PixelPool.Alloc((IntPtr)bsize);
                bool keep = false;
                if (bc1)
                {
                    SfNative.EncodeRows((byte*)px, w, h, layout, false, (byte*)blocks, 0, rows);
                    if (SfNative.Dxt1Psnr((byte*)px, w, h, layout, (byte*)blocks) >= Bc1MinPsnr) keep = true;
                    else { PixelPool.Free(blocks); blocks = IntPtr.Zero; bsize = (long)rows * bw * 16; blocks = PixelPool.Alloc((IntPtr)bsize); bc1 = false; }
                }
                if (!bc1)
                {
                    double gateDb = GateFor(w, h);
                    double limit = 65025.0 * 65025.0 * Math.Max(1, visPx) * 4.0 / Math.Pow(10.0, gateDb / 10.0);
                    long se = 0; bool over = false;
                    for (int r = 0; r < rows && !over; r += 32)
                    {
                        if (!BgIdleWait()) return;
                        se += SfNative.Bc7EncodeRows((byte*)px, w, h, layout, (byte*)blocks, r, Math.Min(rows, r + 32));
                        if (se > limit) over = true;
                    }
                    keep = !over;
                }
                byte[] copy = null;
                if (keep && bsize <= 64L * 1024 * 1024) { copy = new byte[(int)bsize]; Marshal.Copy(blocks, copy, 0, copy.Length); }
                if (keep && copy == null) return;
                if (again && !keep) { KeepOld(path, old); return; }
                if (again) Interlocked.Increment(ref ResRefreshSmaller);
                var packedBlob = keep ? AssetDiskCache.PackBc7(w, h, f, factor, resChecked, padW, padH, copy) : AssetDiskCache.PackBc7Reject(w, h, f, FitLowGate);
#if AUTOTEST
                // 시험 빌드: 처음 50장은 줄여 쓴 것을 다시 풀어 원래 블록과 같은지 본다
                if (keep && Interlocked.Increment(ref bgVerify) <= 50)
                {
                    int vw, vh, vf, vo, vc, vlw, vlh, vpk; float vfa; bool vrc; IntPtr tmp = PixelPool.Alloc(copy.Length);
                    try
                    {
                        bool okv = AssetDiskCache.UnpackBc7(packedBlob, out vw, out vh, out vf, out vfa, out vrc, out vlw, out vlh, out vo, out vc, out vpk) && vc == copy.Length
                            && (vpk > 0 ? AssetDiskCache.UnRle(packedBlob, vo, vpk, tmp, vc, bc1 ? 8 : 16) : true);
                        if (okv) { var back = new byte[vc]; if (vpk > 0) Marshal.Copy(tmp, back, 0, vc); else Buffer.BlockCopy(packedBlob, vo, back, 0, vc); for (int i = 0; i < vc && okv; i++) if (back[i] != copy[i]) okv = false; }
                        if (!okv) { Interlocked.Increment(ref BgVerifyBad); Lg.I("[이미지] 캐시 줄여 쓰기 대조 틀림: " + Path.GetFileName(path)); }
                        else if (vpk > 0) Interlocked.Increment(ref BgVerifyOk);
                    }
                    finally { PixelPool.Free(tmp); }
                }
#endif
                if (cache.Write(AssetDiskCache.Bc7Key(path), packedBlob)) Interlocked.Increment(ref AssetDiskCache.Bc7Writes);
                if (keep) Interlocked.Increment(ref BgKept); else Interlocked.Increment(ref BgRejected);
            }
            finally { if (px != IntPtr.Zero) PixelPool.Free(px); if (blocks != IntPtr.Zero) PixelPool.Free(blocks); }
        }

        internal static bool WaitAllCompress;   // 시험: 압축이 끝날 때까지 기다려 모든 이미지를 압축으로 올린다
        internal static int lateCompress;      // 압축이 절반도 안 됐을 때 게임이 가져간 이미지 수 (그 이미지는 원래대로 유니티가 압축)
        internal static double compressWaitMs; // 절반 넘게 된 압축을 게임이 기다린 시간

        // gate 안에서: 압축 거리에서 빠진(게임이 가져갔거나 건너뜀) 이미지는 마지막 줄 묶음이 끝났을 때 결과·픽셀을 푼다
        private static void ReleaseIfDone(Item c)
        {
            if (c.InFlight > 0) return;
            if (c.Abandoned && c.Blocks != IntPtr.Zero && !c.BlocksReady) { PixelPool.Free(c.Blocks); c.Blocks = IntPtr.Zero; }
            if (c.PixelsOrphan) { PixelPool.Free(c.Pixels); c.Pixels = IntPtr.Zero; c.PixelsOrphan = false; }
            if (c.BlocksOrphan) { if (c.Blocks != IntPtr.Zero) PixelPool.Free(c.Blocks); c.Blocks = IntPtr.Zero; c.BlocksOrphan = false; }
        }

        // 파일을 스레드마다 하나씩 둔 버퍼에 읽는다(이미지마다 새 배열을 만들지 않는다).
        [ThreadStatic] private static byte[] fileBuf;

        private static int ReadInto(string path, ref byte[] buf)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                long n = fs.Length;
                if (n <= 0 || n > int.MaxValue) return 0;
                if (buf == null || buf.Length < n) buf = new byte[Math.Max(n, buf == null ? 0 : buf.Length * 3 / 2)];
                int got = 0;
                while (got < n)
                {
                    int r = fs.Read(buf, got, (int)n - got);
                    if (r <= 0) return 0;
                    got += r;
                }
                return got;
            }
        }

        // ── 3) LoadTexture 안에서 바꿔 부르는 두 함수 ─────────────────────
        // 원래 RDFile.ReadAllBytes(path, out 상태)와 같은 모양이어야 한다. 성공이면 상태 0(게임이 캐시에 넣는 조건).
        // 메인 스레드가 작업 스레드를 기다리는 동안(gate 를 잡은 채로 부름) 게임 화면의 효과 미리 붙이기를 조금 한다. 그동안은 잠금을 놓는다.
        internal static int WaitWorkSteps;
        // 메인 스레드가 작업 스레드를 기다리는 한도. 보통은 길어야 몇 초라 여기 걸리면 무언가 잘못된 것이다: 영원히 멈추지 않고 이 그림만 원래 방식으로 간다(2026-12-25)
        internal static double WaitLimitSec = 30; internal static int WaitGaveUp;
        private static bool WaitedTooLong(long from, Item it, string what)
        {
            if (Stopwatch.GetTimestamp() - from < WaitLimitSec * Stopwatch.Frequency) return false;
            if (WaitGaveUp++ < 10) Lg.W("[이미지] " + what + "를 " + WaitLimitSec.ToString("F0") + "초 넘게 기다려 원래 방식으로: " + it.Path);
            return true;
        }
        private static bool WorkWhileWaiting()
        {
            if (!FfxReuse.GameWait || !DecoBatch.Active) return false;
            Monitor.Exit(gate);
            try { if (!FfxReuse.GameWaitStep(0.5)) return false; WaitWorkSteps++; return true; }
            finally { Monitor.Enter(gate); }
        }

        public static byte[] ReadAllBytes(string path, out ADOFAI.LoadResult loadResult)
        {
            WindowGhost.Tick();
            if (backdrop != null) { var bm = BackdropTake(path); if (bm != null) { loadResult = (ADOFAI.LoadResult)0; return bm; } }
            if (running && path != null && brokenThisLoad.Contains(path)) { brokenSkipped++; loadResult = (ADOFAI.LoadResult)0; return BrokenMarker; }
            Item it = null;
            string why = null;
            if (running)
            {
                long t0 = Stopwatch.GetTimestamp();
#if AUTOTEST
            LoadTrace.At("그림 가져가기");
#endif
                lock (gate)
                {
                    if (firstTakeTicks == 0) firstTakeTicks = t0;
                    if (byExact.TryGetValue(path, out it) || byPath.TryGetValue(path, out it))
                    {
                        // 아직 시작 안 한 것은 기다리지 않는다(순서가 어긋났다는 뜻). 푸는 중이면 끝날 때까지 기다린다.
                        if (it.State == 0) { it.State = 3; notReady++; it = null; why = "순서 어긋남"; }
                        else
                        {
                            while (it.State == 1 && running && !WaitedTooLong(t0, it, "풀기")) { if (!WorkWhileWaiting()) Monitor.Wait(gate, 100); WindowGhost.Tick(); }
                            // 압축이 절반 넘게 됐으면 모든 작업 스레드가 이것부터 마저 하도록 하고 기다린다. 절반도 안 됐으면 그만두고 원래대로(유니티 압축).
                            if (it.State == 2 && it.Blocks != IntPtr.Zero && !it.BlocksReady && !it.Abandoned)
                            {
                                if (WaitAllCompress || it.Bc7 || it.DoneRows * 2 >= it.Rows)
                                {
                                    long w0 = Stopwatch.GetTimestamp();
                                    it.Urgent = true; Monitor.PulseAll(gate);
                                    while (running && !it.BlocksReady && !it.Abandoned && !WaitedTooLong(w0, it, "압축")) { if (it.Bc7 && HelpCompress(it)) { WindowGhost.Tick(); continue; } Monitor.Wait(gate, 20); WindowGhost.Tick(); }
                                    compressWaitMs += (Stopwatch.GetTimestamp() - w0) * 1000.0 / Stopwatch.Frequency;
                                }
                                if (!it.BlocksReady) { it.Abandoned = true; lateCompress++; }
                            }
                            if (it.State == 2) { it.State = 4; pendingBytes -= it.Size + it.BlockSize; DropSkipped(it.Index); Monitor.PulseAll(gate); }
                            else { it = null; why = "해독 못 함(지원하지 않는 형식이거나 오류)"; }
                        }
                    }
                    else why = "미리 풀기 목록에 없음";
                }
                waitMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            }

            if (it == null)
            {
#if AUTOTEST
                if (running && fallbackNotes < 20)
#else
                if (running && Edition.Dev && fallbackNotes < 20)
#endif
                {
                    fallbackNotes++;
                    long len = -1; try { len = new FileInfo(path).Length; } catch { }
                    Lg.I(string.Format("[이미지] 원래 방식으로: {0} ({1}, {2}KB)", Path.GetFileName(path), why, len / 1024));
                }
                if (running) fallback++;
                return RDFile.ReadAllBytes(path, out loadResult);
            }

            loadResult = (ADOFAI.LoadResult)0;
            var marker = new byte[1];
            if (markers == null) markers = new Dictionary<byte[], Item>();
            markers[marker] = it;
            return marker;
        }

        // 게임이 k번째를 가져갔는데 그 앞의 것을 안 가져갔다면 앞으로도 안 쓴다(게임이 걸러낸 것).
        // 풀어 둔 채로 두면 메모리 한도를 차지해 작업 스레드가 멈추므로 바로 버린다. gate 안에서 부른다.
        private static void DropSkipped(int k)
        {
            for (int i = consumed + 1; i < k && i < items.Count; i++)
            {
                var s = items[i];
                if (s.State == 2)
                {
                    pendingBytes -= s.Size + s.BlockSize; s.Abandoned = true;
                    if (s.InFlight > 0) { s.PixelsOrphan = true; if (s.Blocks != IntPtr.Zero) s.BlocksOrphan = true; }   // 압축 중인 묶음이 끝나면 작업 스레드가 푼다
                    else { PixelPool.Free(s.Pixels); s.Pixels = IntPtr.Zero; if (s.Blocks != IntPtr.Zero) { PixelPool.Free(s.Blocks); s.Blocks = IntPtr.Zero; } }
                }
                if (s.State == 0 || s.State == 2) s.State = 3;
            }
            if (k > consumed) consumed = k;
        }

        // 이번 LoadTexture 의 maxSideSize (-1 이 아니면 게임이 LoadImage 뒤에 ShrinkImage 로 픽셀을 다시 읽으므로 압축 결과를 바로 넣지 않는다)
        private static int loadMaxSide = -1;

        internal static int OffloadWorkerCount => Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
        public static void LoadTexturePrefix(int maxSideSize, string filePath)
        {
            loadMaxSide = maxSideSize;
            if (running) loadT0 = Stopwatch.GetTimestamp();
#if AUTOTEST
            auditPath = filePath;
#endif
        }

        // 맵 열기 나눠 보기: 장식 만들기(CreateDecoration) 전체와 그 안의 텍스처 불러오기(LoadTexture) 시간 (불러오기 중에만, 장식마다 두 번 시각 읽기)
        private static long loadT0, loadTicks, createT0, createTicks; private static int createDepth, createCount;
        public static void CreatePrefix() { if (running && createDepth++ == 0) createT0 = Stopwatch.GetTimestamp(); }
        public static Exception CreateFinalizer(Exception __exception)
        {
            if (running && createDepth > 0 && --createDepth == 0)
            {
                createTicks += Stopwatch.GetTimestamp() - createT0;
                createCount++;
            }
            return __exception;
        }

        // 외부 텍스처로 만든 것: LoadTexture 가 돌려줄 게임의 2x2 텍스처 대신 이것을 돌려준다(ExtSwapPostfix)
        static Texture2D swapFrom, swapTo;
        internal static bool ExtInline;   // 메인 스레드에서 바로 만들기(느렸음, 시험용)
        static bool ExtAllowed()
        {
#if AUTOTEST
            if (uploadAudit != null) return false;
#endif
            return ExtTex.Enabled && loadMaxSide == -1;   // 게임이 ShrinkImage 로 2x2 텍스처를 다시 읽는 호출은 원래 길
        }
        static Texture2D WrapRgba(Item it)
        {
            if (it.ExtJob != IntPtr.Zero) { var mj = it.ExtJob; it.ExtJob = IntPtr.Zero; it.Ext = ExtTex.TakeMerged(mj); if (it.Ext == IntPtr.Zero) return null; }
            var nat = it.Ext; it.Ext = IntPtr.Zero; ExtTex.wrapSrc = it.Pixels; ExtTex.wrapSize = it.Size;
            return ExtTex.Wrap(it.Width, it.Height, TextureFormat.RGBA32, nat);
        }
        public static void ExtSwapPostfix(ref Texture2D __result)
        {
            Texture2D from = swapFrom, to = swapTo; swapFrom = swapTo = null;
            if (to == null) return;
            if (__result == null || !ReferenceEquals(__result, from)) { UnityEngine.Object.Destroy(to); return; }   // 돌려줄 것이 바뀌었다(다른 모드): 원래대로 두고 만든 것은 버린다(Tick 이 놓음)
            to.name = from.name; to.wrapMode = from.wrapMode; to.filterMode = from.filterMode; to.anisoLevel = from.anisoLevel;
            __result = to;
            UnityEngine.Object.Destroy(from);
        }
        public static bool LoadImage(Texture2D tex, byte[] data)
#if AUTOTEST
        {
            bool loaded = LoadImageCore(tex, data);
            AuditUpload(tex, loaded);
            return loaded;
        }
        private static bool LoadImageCore(Texture2D tex, byte[] data)
#endif
        {
            WindowGhost.Tick();
            Item it;
            long t0 = Stopwatch.GetTimestamp();
            if ((object)data == BrokenMarker) return false;   // 이번 불러오기에서 이미 깨졌다고 확인된 파일
            if (data == null || markers == null || !markers.TryGetValue(data, out it))
            {
                bool r = ImageConversion.LoadImage(tex, data);
                if (running) fallbackMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                return r;
            }
            markers.Remove(data);
            Texture2D key = tex;
#if AUTOTEST
            LoadTrace.At("그림 넣기", it.Index);
#endif
            ExtTex.PumpMerged();
            if (it.ExtTried)   // 외부 텍스처 스레드가 이 블록을 읽는 중
            {
                long b0 = Stopwatch.GetTimestamp(); bool stuck;
                lock (gate) { while (it.ExtBusy && !WaitedTooLong(b0, it, "텍스처 만들기")) { if (!WorkWhileWaiting()) Monitor.Wait(gate, 100); } stuck = it.ExtBusy; }
                if (stuck) { ExtTex.Enabled = false; fallback++; return ImageConversion.LoadImage(tex, File.ReadAllBytes(it.Path)); }   // 그 스레드가 아직 읽고 있을 수 있어 픽셀은 풀지 않고 둔다
            }
            try
            {
                if (it.Extra && Edition.Dev && !ExtraMatches(it))
                {
                    // 추가 형식이 유니티 결과와 다르면 원래 방식으로 (개발자용 확인 중)
                    fallback++;
                    return ImageConversion.LoadImage(tex, File.ReadAllBytes(it.Path));
                }
                if (it.Jpg && Edition.Dev && it.Factor >= 1f && (jpgSeen++ < 16 || jpgSeen % 32 == 0) && !JpgMatches(it))
                {
                    fallback++;
                    return ImageConversion.LoadImage(tex, File.ReadAllBytes(it.Path));
                }
                if(it.CachedBlocks&&(it.Bc7?loadMaxSide!=-1:(loadMaxSide!=-1||!TexCompress.Planned)))
                {
                    fallback++;return ImageConversion.LoadImage(tex,File.ReadAllBytes(it.Path));
                }
                bool mergedRgba = it.ExtRgba && it.ExtJob != IntPtr.Zero;
                if (it.Bc7 && it.Blocks != IntPtr.Zero && it.BlocksReady && loadMaxSide == -1)
                {
                    // VRAM 맞춤 압축: 원본 해상도 BC7 을 바로 넣는다(크기 그대로라 스프라이트 크기 기준도 그대로)
                    var fmt7 = it.Bc1 ? TextureFormat.DXT1 : TextureFormat.BC7;
                    Texture2D ext = null;
                    if (it.ExtJob != IntPtr.Zero && !it.ExtRgba && ExtAllowed()) { var mj = it.ExtJob; it.ExtJob = IntPtr.Zero; it.Ext = ExtTex.TakeMerged(mj); }
                    if (it.Ext != IntPtr.Zero && !it.ExtRgba && ExtAllowed()) { var nat = it.Ext; it.Ext = IntPtr.Zero; ExtTex.wrapSrc = it.Blocks; ExtTex.wrapSize = it.BlockSize; ext = ExtTex.Wrap(it.Width, it.Height, fmt7, nat); }
                    else if (ExtInline && ExtAllowed()) ext = ExtTex.Make(it.Width, it.Height, fmt7, it.Blocks, it.BlockSize);
                    if (ext != null) { swapFrom = tex; swapTo = ext; key = ext; }
                    else TexPut.Put(tex, it.Width, it.Height, fmt7, it.Blocks, it.BlockSize);
                    Bc7Used++;
                }
                else if (it.Blocks != IntPtr.Zero && it.BlocksReady && loadMaxSide == -1 && (it.CachedBlocks||TexCompress.DirectAllowed))
                {
                    // 곧 압축될 것이 확인된 맵: 원본을 넣지 않고 압축 결과를 바로 (TexCompress.DirectAllowed)
                    TexPut.Put(tex, it.Width, it.Height, it.Dxt5 ? TextureFormat.DXT5 : TextureFormat.DXT1, it.Blocks, it.BlockSize);
                    TexCompress.MarkDirect(tex);
                }
                else if ((it.Ext != IntPtr.Zero || mergedRgba) && it.ExtRgba && ExtAllowed() && !TexCompress.Planned && (TextureFormat)it.Format == TextureFormat.RGBA32
                    && (key = WrapRgba(it)) != null)
                {
                    swapFrom = tex; swapTo = key;
                    // 칸을 합친 그림은 내려놓을 수 없다(D3D11: 칸 텍스처는 OfferResources 대상이 아님): 기록하지 않는다
                    if (!mergedRgba && ImageOffload.RecordingEnabled && loadMaxSide == -1 && it.Offload != null) ImageOffload.RecordUpload(key, it.Offload);
#if AUTOTEST
                    else if (!mergedRgba && ImageOffload.RecordingEnabled && it.HashLength != 0) RawNoRecord++;
#endif
                }
                else if (!it.Plain && ExtInline && ExtAllowed() && !TexCompress.Planned && !ImageOffload.RecordingEnabled && (TextureFormat)it.Format == TextureFormat.RGBA32 && !(it.Blocks != IntPtr.Zero && it.BlocksReady)
                    && (key = ExtTex.Make(it.Width, it.Height, TextureFormat.RGBA32, it.Pixels, it.Size)) != null)
                {
                    swapFrom = tex; swapTo = key;
                }
                else
                {
                    key = tex;
                    TexPut.Put(tex, it.Width, it.Height, (TextureFormat)it.Format, it.Pixels, it.Size);
                    // Only a known final upload qualifies. Game ShrinkImage/Compress
                    // paths and the direct DXT path deliberately have no provenance.
                    if (ImageOffload.RecordingEnabled && !TexCompress.Planned && loadMaxSide == -1 && it.Offload != null)
                        ImageOffload.RecordUpload(tex, it.Offload);
#if AUTOTEST
                    else if (ImageOffload.RecordingEnabled && it.HashLength != 0) RawNoRecord++;
#endif
                    // 미리 압축한 것은 압축 순간(PACL2 의 Compress, 또는 저사양 옵션의 Apply)에 넣도록 맡긴다
                    if (it.Blocks != IntPtr.Zero && it.BlocksReady && !it.Bc7) { TexCompress.Register(tex, it.Blocks, it.BlockSize, it.Dxt5, it.Width, it.Height, (TextureFormat)it.Format); it.Blocks = IntPtr.Zero; }
                }
                if (it.Factor < 1f) shrunk[key] = it.Factor;
                texLogical.Remove(key);
                if (it.LogicalW > 0) texLogical.Add(key, it.Factor < 1f && it.OrigW > 0 && it.OrigH > 0 ? new[] { it.OrigW, it.OrigH, it.LogicalW, it.LogicalH } : new[] { it.LogicalW, it.LogicalH, it.LogicalW, it.LogicalH });   // 채운 텍스처(줄이고 채웠으면 파일 크기도)
                else if (it.Factor < 1f && it.OrigW > 0 && it.OrigH > 0) texLogical.Add(key, new[] { it.OrigW, it.OrigH, key.width, key.height });   // 스프라이트를 만들 때 크기 기준을 맞춘다
                ShapeCellsCpu.Register(key, it.Cells);
                ShapeCellsCpu.RegisterOpaque(key, it.Opaque);
                used++;
#if AUTOTEST
            LoadTrace.At("그림 넣음", it.Index);
#endif
                putMs += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                return true;
            }
            catch (Exception ex)
            {
                Lg.E("[이미지] 넣기 실패, 원래 방식으로: " + ex.Message);
                fallback++;
                return ImageConversion.LoadImage(tex, File.ReadAllBytes(it.Path));
            }
            finally
            {
                // 작업 스레드가 아직 이 픽셀로 압축 중인 묶음이 있으면 풀기를 그쪽에 맡긴다(마지막 묶음이 끝나면 작업 스레드가 푼다)
                if (it.ExtJob != IntPtr.Zero) { ExtTex.DropMerged(it.ExtJob); it.ExtJob = IntPtr.Zero; }
                if (it.Ext != IntPtr.Zero) { ExtTex.ReleaseNative(it.Ext); it.Ext = IntPtr.Zero; }   // 만들어 두었지만 쓰지 않음(원래 길로 감)
                lock (gate)
                {
                    if (it.InFlight > 0) { it.PixelsOrphan = true; if (it.Blocks != IntPtr.Zero) it.BlocksOrphan = true; }
                    else
                    {
                        TexPut.Free(it.Pixels, it.Size); it.Pixels = IntPtr.Zero;
                        if (it.Blocks != IntPtr.Zero) { TexPut.Free(it.Blocks, it.BlockSize); it.Blocks = IntPtr.Zero; }
                    }
                }
            }
        }

        // ── 추가 형식(8비트 흑백·흑백+알파, 16비트 RGBA) ──
        // 유니티 LoadImage 가 이 형식들을 어떤 텍스처 형식·바이트로 만드는지와 똑같아야 쓸 수 있다. 개발자용에서만 풀고, 넣기 전에
        // 같은 파일을 유니티로 풀어 형식·크기·바이트 전체를 비교한다. 같으면 우리 것을 쓰고 다르면 유니티 결과를 쓴다(로그에 남김).
        // 모든 형식에서 같음이 확인되면 플레이어용에서도 켠다.
        // 2026-09-26 확인: 16비트 RGBA(2692x2833), 흑백+알파(2000x2000) 모두 유니티 결과와 형식·바이트 전부 같음 -> 모두에게 켠다(개발자용은 계속 비교)
        internal static bool ExtraFormats = true;
        internal static int ExtraSame, ExtraDiff;
        private static bool ExtraMatches(Item it)
        {
            string desc;
            string why = DiffFromUnity(it, out desc);
            if (why == null) ExtraSame++; else ExtraDiff++;
            Lg.I("[이미지] 추가 형식 확인 " + Path.GetFileName(it.Path) + " (" + desc + "): " + (why == null ? "유니티와 같음" : "다름 - " + why));
            return why == null;
        }

        // (개발자용) libjpeg-turbo 로 푼 JPG 를 유니티로도 풀어 비교. 맵마다 앞 16장과 그 뒤 32장마다 한 장. 다를 때만 로그.
        private static int jpgSeen;
        private static int maxTexture = 16384;
        private static bool JpgMatches(Item it)
        {
            string desc;
            string why = DiffFromUnity(it, out desc);
            Interlocked.Increment(ref TurboJpeg.DevChecks);
            if (why != null)
            {
                Interlocked.Increment(ref TurboJpeg.DevMismatch);
                Lg.I("[이미지] JPG 유니티와 다름 " + Path.GetFileName(it.Path) + " (" + desc + "): " + why + " -> 원래 방식으로");
            }
            return why == null;
        }

        // 같은 파일을 유니티 LoadImage 로 풀어 형식·크기·바이트 전체를 비교한다. 같으면 null, 다르면 까닭.
#if AUTOTEST
        // 시험: 폴더의 PNG 를 모두 우리 해독기와 유니티로 풀어 형식·크기·바이트를 비교한다(형식·비트마다 묶어서)
        private static bool ByValue;
        internal static string PngCheck(string dir)
        {
            ByValue = true;
            var kinds = new SortedDictionary<string, int[]>(); var first = new Dictionary<string, string>(); byte[] buf = null; int max = SystemInfo.maxTextureSize; bool was = PngDecoder.GrayVerified; PngDecoder.GrayVerified = true;
            try
            {
                foreach (var p in Directory.GetFiles(dir, "*.png"))
                {
                    var h = File.ReadAllBytes(p); string k = "색" + h[25] + " " + h[24] + "비트" + (Path.GetFileName(p).Contains("_t1") || p.Contains("_key") ? " 투명색" : ""); int[] n; if (!kinds.TryGetValue(k, out n)) kinds[k] = n = new int[3];
                    DecodedImage d; string desc; if (!DecodeFile(p, ref buf, 0, max, true, out d, false)) { n[2]++; var u = new Texture2D(2, 2, TextureFormat.RGBA32, false); ImageConversion.LoadImage(u, h); if (!first.ContainsKey(k)) first[k] = "못 풂, 유니티 " + u.format; UnityEngine.Object.DestroyImmediate(u); continue; }
                    string why = DiffFromUnity(new Item { Path = p, Width = d.Width, Height = d.Height, Format = d.Format, Pixels = d.Pixels, Size = d.Size }, out desc); PixelPool.Free(d.Pixels);
                    if (why == null) n[0]++; else { n[1]++; if (!first.ContainsKey(k)) first[k] = Path.GetFileName(p) + " (" + desc + ") " + why; }
                }
            }
            finally { PngDecoder.GrayVerified = was; ByValue = false; }
            var sb = new System.Text.StringBuilder(); foreach (var kv in kinds) { string f; first.TryGetValue(kv.Key, out f); sb.Append("\n  ").Append(kv.Key).Append(": 같음 ").Append(kv.Value[0]).Append(" 다름 ").Append(kv.Value[1]).Append(" 못 풂 ").Append(kv.Value[2]).Append(f == null ? "" : " | " + f); }
            return sb.ToString();
        }
#endif
        private static unsafe string DiffFromUnity(Item it, out string desc)
        {
            Texture2D u = null;
            desc = "";
            try
            {
                u = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                ImageConversion.LoadImage(u, File.ReadAllBytes(it.Path));
                desc = u.format + " " + u.width + "x" + u.height;
                string why = null;
#if AUTOTEST
                if (ByValue && u.format != (TextureFormat)it.Format && u.width == it.Width && u.height == it.Height && (it.Format == (int)TextureFormat.RGBA32 || it.Format == (int)TextureFormat.RGB24))
                {   // 바이트 순서만 다른 형식: 픽셀 값으로
                    var c = u.GetPixels32(); byte* q = (byte*)it.Pixels; int st = it.Format == (int)TextureFormat.RGB24 ? 3 : 4;
                    for (int i = 0; i < c.Length; i++, q += st) if (c[i].r != q[0] || c[i].g != q[1] || c[i].b != q[2] || c[i].a != (st == 4 ? q[3] : 255)) return "픽셀 " + i + " 부터 다름 (유니티 " + c[i] + ", 우리 " + q[0] + "," + q[1] + "," + q[2] + "," + (st == 4 ? q[3] : 255) + ")";
                    return null;
                }
#endif
                if (u.format != (TextureFormat)it.Format) why = "형식 " + u.format + " / 우리 " + (TextureFormat)it.Format;
                else if (u.width != it.Width || u.height != it.Height) why = "크기 " + u.width + "x" + u.height + " / 우리 " + it.Width + "x" + it.Height;
                else
                {
                    var raw = u.GetRawTextureData<byte>();
                    if (raw.Length != it.Size) why = "바이트 수 " + raw.Length + " / 우리 " + it.Size;
                    else
                    {
                        byte* p = (byte*)it.Pixels;
                        for (int i = 0; i < raw.Length; i++) if (raw[i] != p[i]) { why = "바이트 " + i + " 번째부터 다름 (유니티 " + raw[i] + ", 우리 " + p[i] + ")"; break; }
                    }
                }
                return why;
            }
            catch (Exception ex) { return "확인 실패: " + ex.Message; }
            finally { if (u != null) UnityEngine.Object.Destroy(u); }
        }

        // ── 끝 ─────────────────────────────────────────────────────────
        public static Exception End(scnGame __instance, Exception __exception)
        {
#if AUTOTEST
            EndLoadBAudit(__exception == null);
#endif
            UploadBudget.Restore();
            CloseEarly();
            try { BgStart(); } catch { }   // 이번 열기에서 미룬 BC7 압축을 뒤에서
            if (__exception is NullReferenceException) { try { WhyNull(__instance); } catch (Exception ex) { Lg.I("[장식 불러오기] 원인 찾기 실패: " + ex.Message); } }
            if (running)
            {
                double total = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                LastSide = sideNow; LastShrunk = shrunkCount; LastSavedMB = Interlocked.Read(ref savedBytes) / 1048576f; AnyLoad = true;
                LastImages = used + fallback; LastStored = (int)Bc7Cached; LastSeconds = total / 1000.0;
                Last = string.Format("미리 푼 것 {0}장(넣기 {5:F0}ms), 원래 방식 {1}장({6:F0}ms, 순서 어긋남 {2}), 기다림 {3:F0}ms, GC {7}번, 전체 {4:F1}초" + (shrunkCount > 0 ? ", 줄인 이미지 " + shrunkCount + "장 (긴 변 " + (sideNow > 0 ? sideNow : FitRejectSide) + ", VRAM 약 " + LastSavedMB.ToString("F0") + "MB 아낌)" : ""),
                    used, fallback, notReady, waitMs, total / 1000.0, putMs, fallbackMs, GC.CollectionCount(0) - gcAtStart) + TexCompress.EndLoad() + (Bc7PartTried > 0 ? string.Format(", 2영역 모드로 다시 {0}장(통과 {1}, 미달 {2})", Bc7PartTried, Bc7PartWon, Bc7PartLost) : "") + (ExtTex.Made + ExtTex.Wrapped > 0 ? ", " + ExtTex.State() : "") + (ShapeCellsCpu.FusedUsed > 0 ? ", 형태 칸 해독과 함께 " + ShapeCellsCpu.FusedUsed + "장" : "") + (ShapeCellsCpu.FusedChecked > 0 ? string.Format(", 형태 칸 대조 {0}장 다름 {1}", ShapeCellsCpu.FusedChecked, ShapeCellsCpu.FusedDiff) : "") + (lateCompress > 0 ? ", 압축이 늦어 원래대로 " + lateCompress + "장" : "") + (Bc7Planned > 0 ? string.Format(", VRAM 맞춤 압축 BC7 {0}장 넣음 (그중 디스크 캐시 {4}장, 새로 압축 {5}장 평균 {2:F1}dB 최저 {3:F1}dB, 화질 미달로 원본 {1}장, BC7 압축 스레드 합계 {6:F1}초, 메인 스레드가 도운 묶음 {7}개, 미달이 확실해 건너뛴 블록 줄 {8}{9})", Bc7Used, Bc7Rejected, Bc7Planned - Bc7Cached - Bc7Rejected - Bc1Used > 0 ? Bc7PsnrSum / (Bc7Planned - Bc7Cached - Bc7Rejected - Bc1Used) : 0, Bc7PsnrMin, Bc7Cached, Bc7Planned - Bc7Cached - Bc7Rejected - Bc1Used, Bc7EncodeTicks / (double)Stopwatch.Frequency, Bc7MainChunks, Bc7SkippedRows, Bc1Used + Bc1Fallback > 0 ? string.Format(", 그중 불투명 BC1 {0}장 평균 {1:F1}dB 최저 {2:F1}dB, BC1 화질 미달로 BC7 {3}장", Bc1Used, Bc1Used > 0 ? Bc1PsnrSum / Bc1Used : 0, Bc1PsnrMin, Bc1Fallback) : "") : "") + (PadCount > 0 ? ", 4의 배수로 채움 " + PadCount + "장" : "") + (ProbeRejects + ProbeBc1Skips > 0 ? ", 맛보기로 압축 건너뜀 " + ProbeRejects + "장·BC1 건너뜀 " + ProbeBc1Skips + "장" : "") + (ResHalf + ResQuarter > 0 ? string.Format(", 해상도 고르기: 1/2 {0}장 1/4 {1}장(픽셀 {2:F0}M 줄임, 표본으로 거른 것 {3})", ResHalf, ResQuarter, ResSavedBytes / 1e6, ResProbeSkips) : "") + (brokenSkipped > 0 ? ", 깨진 이미지 다시 읽지 않음 " + brokenSkipped + "번" : "")
                    + string.Format(" | 장식 만들기 {0}개 {1:F0}ms, 그중 텍스처 불러오기 {2:F0}ms", createCount, createTicks * 1000.0 / Stopwatch.Frequency, loadTicks * 1000.0 / Stopwatch.Frequency) + (compressWaitMs > 0 ? string.Format(", 압축 마저 기다림 {0:F0}ms", compressWaitMs) : "")
                    + string.Format(" | 작업 스레드 쉼 합계 {0:F1}초(그중 풀어 둔 양 한도 {1:F1}초), 메인이 첫 이미지를 가져간 때 {2:F1}초, 작업 스레드 파일 읽기 {3:F1}초·해독 전체 {4:F1}초·형태 칸 {5:F1}초 | 해상도 고르기 {6:F1}초·채우기 {7:F1}초·맛보기 {8:F1}초·BC1(압축+검사) {9:F1}초", workerIdleTicks / (double)Stopwatch.Frequency, workerFullTicks / (double)Stopwatch.Frequency, firstTakeTicks > 0 ? (firstTakeTicks - startTicks) / (double)Stopwatch.Frequency : -1, wReadTicks / (double)Stopwatch.Frequency, wDecodeTicks / (double)Stopwatch.Frequency, wCellsTicks / (double)Stopwatch.Frequency, tkRes / (double)Stopwatch.Frequency, tkPad / (double)Stopwatch.Frequency, tkProbe / (double)Stopwatch.Frequency, tkBc1 / (double)Stopwatch.Frequency);
                if (CacheWriter.Written + CacheWriter.Inline > 0) Last += " | 캐시 " + CacheWriter.State();
                try
                {
                    var used = new List<string>(items.Count); lock (gate) foreach (var it in items) used.Add(it.Path);
                    WarmFiles.Save(__instance.levelPath, used, TexCompress.Planned ? AssetDiskCache.DxtVariant(sideNow) : AssetDiskCache.Bc7Variant(AssetDiskCache.KeySide));
                    WarmFiles.Finished(__instance.levelPath); if (WarmFiles.Last.Length > 0) Last += " | 파일 " + WarmFiles.Last;
                }
                catch { }
                Last += string.Format(" | 크기 미리 읽기 {0}장 {1:F0}ms(색인 {2}줄 {3:F1}ms, 그대로 쓴 것 {4}, 새로 읽은 것 {5})", PrewarmPaths, PrewarmMs, DimsIndex.Loaded, DimsIndex.LoadMs, DimsIndex.Hits, DimsIndex.Added);
#if AUTOTEST
                if (BlobVerify) { Last += " 캐시 풀기 대조 " + BlobChecked + "장, 다름 " + BlobDiff + "장(네이티브 " + BlobNative + ")"; BlobChecked = BlobDiff = 0; } BlobNative = 0;
                if (PrewarmVerify) { Last += " 크기 대조 " + PrewarmChecked + "장, 다름 " + PrewarmDiff + "장"; PrewarmChecked = PrewarmDiff = 0; }
#endif
                PrewarmPaths = 0; PrewarmMs = 0;
                if (PersistentBlobCache.ListFiles != 0 || PersistentBlobCache.ListMisses > 0) Last += string.Format(" | 캐시 폴더 목록 {0}개 {1:F1}ms, 목록에 없어 바로 넘긴 것 {2}번, 키 정보 다시 쓴 것 {3}번", PersistentBlobCache.ListFiles, PersistentBlobCache.ListMs, PersistentBlobCache.ListMisses, PersistentBlobCache.IdentHits);
                if (PixelPool.Reused > 0) Last += " | " + PixelPool.State();
                Lg.I("[이미지] " + Last);
                double tk = Stopwatch.Frequency / 1000.0;
                Lg.I(string.Format("[이미지] 해독 시간(작업 스레드 {0}개 합계): 압축 풀기 {1:F0}ms, 필터 되돌리기 {2:F0}ms, 줄이기 {7:F0}ms({8:F0}M 픽셀), 필터·줄이기 한 번에 {9}장 {10:F0}ms({11:F0}M 픽셀), 흘려 풀기·줄이기 {12}장 {13:F0}ms({14:F0}M 픽셀, 못 한 것 {15}) | 새로 맡은 형식(흑백·인터레이스) {3}장 | libdeflate {4}장, 원래 zlib 로 다시 푼 것 {5}장 ({6})",
                    workers.Length, PngDecoder.InflateTicks / tk, PngDecoder.FilterTicks / tk, PngDecoder.NewKinds, PngDecoder.NativeImages, PngDecoder.NativeFallbacks, NativeInflate.Status, PngDecoder.DownscaleTicks / tk, PngDecoder.DownscalePixels / 1e6, PngDecoder.FusedImages, PngDecoder.FusedTicks / tk, PngDecoder.FusedPixels / 1e6, PngDecoder.StreamImages, PngDecoder.StreamTicks / tk, PngDecoder.StreamPixels / 1e6, PngDecoder.StreamFallbacks) + string.Format(" | 흘려 풀기 {0}장 {1:F0}ms(못 한 것 {2})", PngDecoder.RowsImages, PngDecoder.RowsTicks / tk, PngDecoder.RowsFallbacks)
#if DEV || AUTOTEST
                    + (PngDecoder.RowsVerify ? " 대조 " + PngDecoder.RowsChecked + "장 다름 " + PngDecoder.RowsDiffer : "")
#endif
                    + SfNative.Summary() + TurboJpeg.Summary());
                Resilience.Phase("메뉴·편집");
            }
            Stop();
            // 로딩 동안 꺼 둔 GC를 되돌리고 한 번에 치운다(곡 중이 아니라 멈춰도 괜찮은 순간).
            if (gcWasOn)
            {
                gcWasOn = false;
                try
                {
                    UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Enabled;
                    long t0 = Stopwatch.GetTimestamp();
                    GC.Collect();
                    GcControl.NoteClean();
                    Lg.I(string.Format("[이미지] 로딩 뒤 GC 한 번 {0:F0}ms",
                        (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency));
                }
                catch { }
            }
            // 장식을 다 만든 직후 몇 프레임은 장식들이 처음 움직이며(블렌드 재질 만들기 등) 60ms 쯤 걸린다.
            // 곡 시작 전 편집 화면에서 끊김으로 잡혔는데 맵 불러오기의 끝부분이므로 불러오기로 적는다.
            AfterLoadLogAt = Time.realtimeSinceStartup + 3f;   // 게임이 이전 맵 이미지를 치운 뒤(ReloadAssets 끝)에 남은 양을 적는다
            // 장식 수에 비례하는 전체 훑기 두 개는 이 열기 프레임 안에서(따로 된 프레임이면 Arche 100~140ms 끊김)
#if AUTOTEST
            long scanStart = LoadRAudit.Start();
#endif
            var sceneRenderers = BgCamSkip.ScanNow(); ObjRoom.Check("맵 열기"); HierFit.Check("맵 열기");
#if AUTOTEST
            LoadRAudit.End("bgcam.scan", scanStart);
            scanStart = LoadRAudit.Start();
#endif
            FlashSkip.FindNow();
#if AUTOTEST
            LoadRAudit.End("flash.find", scanStart);
            scanStart = LoadRAudit.Start();
#endif
            ObjFloorBatch.BuildNow(sceneRenderers);
#if AUTOTEST
            LoadRAudit.End("objfloor.build-now", scanStart);
#endif
            TrackFloorBatch.BuildNow();
            ShaderWarm.LevelChanged = true;   // 새 장식/이벤트가 올라왔다: 다음 곡 시작 때 필터 셰이더를 다시 본다
            ShaderWarm.AfterLoad();           // 필터 셰이더는 곡 시작이 아니라 지금(불러오기 끝) 데운다
            PerfOverlay.MarkLoading(SettingsWindow.T("맵 불러오기", "Level load"));
            return __exception;
        }

        private static double putMs, fallbackMs;
        private static int fallbackNotes;   // (개발자용) 원래 방식으로 간 이미지 이름을 맵마다 20장까지
        private static int gcAtStart;
        private static bool gcWasOn;

        internal static void Stop()
        {
            UploadBudget.Restore();
            Thread[] ws;
            lock (gate)
            {
                running = false;
                Monitor.PulseAll(gate);
                ws = workers;
                workers = new Thread[0];
            }
            try { starter?.Join(5000); } catch { } starter = null;
            foreach (var t in ws) { try { t.Join(5000); } catch { } }
            lock (gate)
            {
                foreach (var it in items)
                {
                    if (it.ExtJob != IntPtr.Zero) { ExtTex.DropMerged(it.ExtJob); it.ExtJob = IntPtr.Zero; }
                    if (it.Ext != IntPtr.Zero) { ExtTex.ReleaseNative(it.Ext); it.Ext = IntPtr.Zero; }
                    if (it.State != 2) continue;
                    it.Abandoned = true;
                    if (it.InFlight > 0) { if (it.Pixels != IntPtr.Zero) it.PixelsOrphan = true; if (it.Blocks != IntPtr.Zero) it.BlocksOrphan = true; continue; }   // (5초 넘게 압축 중인 것) 끝나면 작업 스레드가 푼다
                    if (it.Pixels != IntPtr.Zero) { PixelPool.Free(it.Pixels); it.Pixels = IntPtr.Zero; }
                    if (it.Blocks != IntPtr.Zero) { PixelPool.Free(it.Blocks); it.Blocks = IntPtr.Zero; }
                }
                items = new List<Item>();
                byPath = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase); byExact = new Dictionary<string, Item>(StringComparer.Ordinal);
                pendingBytes = 0;
            }
            PixelPool.End(); PersistentBlobCache.IdentEnd();
            ExtTex.PumpMerged();   // 버린 칸 합침 텍스처를 렌더 스레드에서 정리
            if (markers != null) markers.Clear();
        }
    }
}
