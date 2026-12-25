using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 맵 열기: 배경 이미지(CustomBackground 의 bgImage)를 맵 파일을 읽은 직후 작업 스레드에서 원래 크기로 풀어 둔다 (2026-12-21).
    //   게임은 ReloadAssets -> UpdateBackgroundSprites 에서 배경을 메인 스레드로 읽고 푼다(LoadImage). 장식 이미지 미리 풀기(Begin)는
    //   그 뒤의 UpdateDecorationObjects 에서 시작해 배경은 원래 길이었다(프로파일: DD 약 250ms, Arche 약 130ms, HELLO 약 28ms).
    //   LoadLevel 이 끝나면 같은 경로(Path.Combine(맵 폴더, bgImage))를 장식 이미지와 같은 해독기(DecodeFile)로 줄이지 않고 푼다.
    //   게임이 그 파일을 읽을 때(ReadAllBytes) 표시 바이트를 넘기고 LoadImage 대신 그 픽셀을 넣는다(외부 텍스처·압축 없이 TexPut.Put).
    //   쓰지 않은 것은 장식 미리 풀기 시작(Begin)이나 다음 맵 열기 때 버린다.
    public static partial class ImagePrefetch
    {
        internal static bool Backdrop = true;
        internal static int BackdropStarted, BackdropUsed, BackdropDropped;
        private static Dictionary<string, System.Threading.Tasks.Task<Item>> backdrop;

        internal static void InstallBackdrop(Harmony harmony)
        {
            var m = AccessTools.Method(typeof(scnGame), "LoadLevel", new[] { typeof(string), typeof(ADOFAI.LoadResult).MakeByRefType() });
            if (m == null) { Lg.I("[이미지] 배경 미리 풀기: scnGame.LoadLevel 없음"); return; }
            harmony.Hook(m, postfix: new HarmonyMethod(typeof(ImagePrefetch), nameof(BackdropPostfix)));
        }

        public static void BackdropPostfix(scnGame __instance, bool __result)
        {
            FfxReuse.PlanAhead(__instance, __result);
            ImageOffload.LevelLoaded();   // 맵을 새로 읽음: 이미지 맡기기 계획 다시 하기 재사용 무효
            BackdropDrop();
            if (!Backdrop || !Enabled || swapped != 2 || !__result || __instance == null) return;
            try
            {
                var events = __instance.events; string lp = __instance.levelPath;
                if (events == null || string.IsNullOrEmpty(lp) || __instance.imgHolder == null) return;
                var cached = spritesField != null ? spritesField.GetValue(__instance.imgHolder) as System.Collections.IDictionary : null;
                string dir = Path.GetDirectoryName(lp); int limit = SystemInfo.maxTextureSize; bool extra = ExtraFormats;
                foreach (var ev in events)
                {
                    if (ev == null || ev.eventType != ADOFAI.LevelEventType.CustomBackground) continue;
                    if (!ev.ContainsKey("bgImage")) continue;
                    var raw = ev["bgImage"]; string text = raw?.ToString();
                    if (string.IsNullOrEmpty(text) || cached != null && cached.Contains(text)) continue;   // 이미 올라온 것은 게임이 다시 읽지 않는다
                    string path = Path.Combine(dir, text);
                    bool jpgName = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
                    if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !(jpgName && TurboJpeg.Available)) continue;
                    if (backdrop == null) backdrop = new Dictionary<string, System.Threading.Tasks.Task<Item>>(StringComparer.Ordinal);
                    if (backdrop.ContainsKey(path) || brokenThisLoad.Contains(path)) continue;
                    backdrop[path] = System.Threading.Tasks.Task.Run(() => BackdropDecode(path, limit, extra)); BackdropStarted++;
                }
            }
            catch (Exception e) { Lg.I("[이미지] 배경 미리 풀기 실패: " + e.Message); BackdropDrop(); }
        }

        private static Item BackdropDecode(string path, int limit, bool extra)
        {
            byte[] buf = null; DecodedImage d;
            try
            {
                if (!DecodeFile(path, ref buf, 0, limit, extra, out d, false) || d.Pixels == IntPtr.Zero) { if (d.Pixels != IntPtr.Zero) TexPut.Free(d.Pixels, d.Size); return null; }
                if (d.Factor < 1f) { TexPut.Free(d.Pixels, d.Size); return null; }
                return new Item { Path = path, State = 4, Width = d.Width, Height = d.Height, Format = d.Format, Pixels = d.Pixels, Size = d.Size, Extra = d.Extra, Jpg = d.Jpg, Plain = true };
            }
            catch { return null; }
            finally { try { NativeInflate.FreeThread(); TurboJpeg.FreeThread(); } catch { } }
        }

        // ReadAllBytes 맨 앞에서: 미리 푼 배경이면 표시 바이트
        private static byte[] BackdropTake(string path)
        {
            if (backdrop == null || path == null || !backdrop.TryGetValue(path, out var t)) return null;
            backdrop.Remove(path);
            Item it; try { it = t.Result; } catch { it = null; }
            if (it == null) return null;
            BackdropUsed++;
#if AUTOTEST
            if (BackdropVerify) BackdropCheck(it);
#endif
            var marker = new byte[1];
            if (markers == null) markers = new Dictionary<byte[], Item>();
            markers[marker] = it;
            return marker;
        }

#if AUTOTEST
        internal static bool BackdropVerify = false; internal static int BackdropSame, BackdropDiff, BackdropOtherFormat;   // 시험 빌드 대조(다름 0 확인됨). 켜 두면 시험 빌드의 열기 시간을 부풀려(DD 약 0.4초) 기본 끔, sfield 로 켬
        // 유니티 LoadImage 결과와 픽셀 바이트 대조
        private static unsafe void BackdropCheck(Item it)
        {
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                ImageConversion.LoadImage(t, File.ReadAllBytes(it.Path));
                if (t.width != it.Width || t.height != it.Height) { BackdropDiff++; Lg.I("[이미지] 배경 대조: 크기 다름 " + it.Path); return; }
                var raw = t.GetRawTextureData<byte>();
                byte* a = (byte*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(raw), b = (byte*)it.Pixels;
                long px = (long)it.Width * it.Height;
                var tf = t.format; var of = (TextureFormat)it.Format;
                if (tf == of)
                {
                    if (raw.Length < it.Size) { BackdropDiff++; Lg.I("[이미지] 배경 대조: 길이 " + raw.Length + " / " + it.Size); return; }
                    for (long i = 0; i < it.Size; i++) if (a[i] != b[i]) { BackdropDiff++; Lg.I("[이미지] 배경 대조: 바이트 " + i + " 다름 " + it.Path); return; }
                }
                else if (tf == TextureFormat.ARGB32 && of == TextureFormat.RGBA32 && raw.Length >= px * 4 && it.Size >= px * 4)
                {
                    for (long k = 0; k < px; k++) { long i = k * 4; if (a[i] != b[i + 3] || a[i + 1] != b[i] || a[i + 2] != b[i + 1] || a[i + 3] != b[i + 2]) { BackdropDiff++; Lg.I("[이미지] 배경 대조: 픽셀 " + k + " 다름 " + it.Path); return; } }
                }
                else { BackdropOtherFormat++; Lg.I("[이미지] 배경 대조: 형식 " + tf + " / " + of); return; }
                BackdropSame++;
            }
            catch (Exception e) { Lg.I("[이미지] 배경 대조 실패: " + e.Message); }
            finally { UnityEngine.Object.Destroy(t); }
        }
#endif
        internal static void BackdropDrop()
        {
            var b = backdrop; backdrop = null;
            if (b == null) return;
            foreach (var kv in b)
            {
                Item it; try { it = kv.Value.Result; } catch { it = null; }
                if (it != null && it.Pixels != IntPtr.Zero) { TexPut.Free(it.Pixels, it.Size); it.Pixels = IntPtr.Zero; }
                BackdropDropped++;
            }
        }
    }
}
