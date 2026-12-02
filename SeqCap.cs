#if AUTOTEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 자동 시험 전용. 곡이 도는 채로 연속 프레임의 장면(camRT, HUD 전)을 VRAM 에 그대로 쌓아 두었다가
    // 다 모은 뒤 파일로 쓴다. 시간 복원이 낼 수 있는 상한을 오프라인에서 재기 위한 자료다.
    internal sealed class SeqCap : MonoBehaviour
    {
        private static SeqCap self;
        private bool busy, ready;
        private string error;
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef =
            AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");

        // 후처리(OnRenderImage) 를 끄고 장면만 뜰 때. 게임이 박자마다 다시 켜므로 그리기 직전마다 끈다.
        private readonly HashSet<MonoBehaviour> off = new HashSet<MonoBehaviour>();
        private static readonly Dictionary<Type, bool> isFx = new Dictionary<Type, bool>();

        private void DisableFx(Camera c)
        {
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            if (rt == null || c.targetTexture != rt) return;
            foreach (var b in c.GetComponents<MonoBehaviour>())
            {
                if (b == null || !b.enabled) continue;
                var t = b.GetType();
                if (!isFx.TryGetValue(t, out bool fx))
                {
                    fx = false;
                    for (var u = t; u != null && u != typeof(MonoBehaviour) && !fx; u = u.BaseType)
                        fx = u.GetMethod("OnRenderImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly) != null;
                    isFx[t] = fx;
                }
                if (fx) { b.enabled = false; off.Add(b); }
            }
        }

        // seqcap <폴더> <장수> [nofx]
        internal static bool Step(string arg)
        {
            if (self == null)
            {
                var go = new GameObject("SF.seqcap");
                DontDestroyOnLoad(go);
                self = go.AddComponent<SeqCap>();
            }
            if (self.busy)
            {
                if (!self.ready) return false;
                self.busy = self.ready = false;
                if (self.error != null) throw new InvalidOperationException(self.error);
                return true;
            }
            bool nofx = arg.EndsWith(" nofx", StringComparison.Ordinal);
            if (nofx) arg = arg.Substring(0, arg.Length - 5);
            int cut = arg.LastIndexOf(' ');
            string dir = arg.Substring(0, cut);
            int count = int.Parse(arg.Substring(cut + 1), CultureInfo.InvariantCulture);
            self.busy = true; self.ready = false; self.error = null;
            self.StartCoroutine(self.Run(dir, count, nofx));
            return false;
        }

        private IEnumerator Run(string dir, int count, bool nofx)
        {
            Camera.CameraCallback disable = DisableFx;
            if (nofx)
            {
                Camera.onPreCull += disable;
                for (int i = 0; i < 3; i++) yield return null;
            }
            var rts = new List<RenderTexture>();
            var meta = new StringBuilder();
            int w = 0, h = 0;
            var wait = new WaitForEndOfFrame();
            for (int i = 0; i < count; i++)
            {
                yield return wait;
                var sc = scrCamera.instance;
                var src = sc != null ? camRTRef(sc) : null;
                if (src == null) { error = "camRT 없음"; break; }
                if (i == 0)
                {
                    w = src.width; h = src.height;
                    meta.AppendLine("size " + w + " " + h + " " + src.format);
                    // 프레임을 모으기 전에 모두 만들어 두어 만드는 시간이 프레임 사이에 끼지 않게 한다.
                    for (int k = 0; k < count; k++)
                    {
                        var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                        rt.Create(); rts.Add(rt);
                    }
                    yield return null; yield return wait;
                    src = camRTRef(sc);
                }
                if (src.width != w || src.height != h) { error = "camRT 크기가 바뀜"; break; }
                var active = RenderTexture.active;
                Graphics.Blit(src, rts[i]);
                RenderTexture.active = active;
                double song = scrConductor.instance != null ? scrConductor.instance.songposition_minusi : double.NaN;
                meta.Append("frame " + i + " " + Time.frameCount + " " + song.ToString("R", CultureInfo.InvariantCulture)
                    + " " + Time.realtimeSinceStartupAsDouble.ToString("R", CultureInfo.InvariantCulture));
                foreach (var c in Camera.allCameras)
                {
                    if (c.targetTexture != src) continue;
                    var p = c.transform.position;
                    meta.Append(string.Format(CultureInfo.InvariantCulture, " | {0} {1:R} {2:R} {3:R} {4:R}",
                        c.name.Replace(' ', '_'), p.x, p.y, c.transform.eulerAngles.z, c.orthographicSize));
                }
                meta.AppendLine();
            }
            string offNames = null;
            if (nofx)
            {
                Camera.onPreCull -= disable;
                var names = new SortedSet<string>();
                foreach (var b in off) if (b != null) { b.enabled = true; names.Add(b.GetType().Name); }
                offNames = "filtersOff " + string.Join(",", names);
                off.Clear();
            }
            if (offNames != null) meta.AppendLine(offNames);
            if (error == null)
            {
                Directory.CreateDirectory(dir);
                var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                for (int i = 0; i < count; i++)
                {
                    var active = RenderTexture.active;
                    RenderTexture.active = rts[i];
                    tex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    RenderTexture.active = active;
                    File.WriteAllBytes(Path.Combine(dir, i.ToString("D3") + ".rgba"), tex.GetRawTextureData());
                    yield return null;
                }
                Destroy(tex);
                File.WriteAllText(Path.Combine(dir, "meta.txt"), meta.ToString());
            }
            foreach (var rt in rts) { rt.Release(); Destroy(rt); }
            ready = true;
        }
    }
}
#endif
