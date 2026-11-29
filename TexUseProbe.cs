#if AUTOTEST
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace StutterFix
{
    // Test only (upper bound of texture streaming): record which map image textures are drawn in a song window,
    // then in another run destroy every other map image texture. Destroying changes the picture if a needed one was missed.
    internal static class TexUseProbe
    {
        static Renderer[] renderers;
        static MaterialPropertyBlock block;
        static readonly HashSet<Texture> seen = new HashSet<Texture>();
        static readonly Dictionary<int, HashSet<Texture>> windows = new Dictionary<int, HashSet<Texture>>();
        static int frames;
        // filtered decorations draw a mesh while their sprite renderer is disabled; the game still reads the sprite texture
        static readonly Dictionary<Renderer, SpriteRenderer> meshSource = new Dictionary<Renderer, SpriteRenderer>();

        static bool MapImage(Texture t)
        {
            if (!(t is Texture2D) || string.IsNullOrEmpty(t.name)) return false;
            return t.name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || t.name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || t.name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
        }
        static string Key(Texture t) => t.name + "|" + t.width + "x" + t.height;
        static long Bytes(Texture2D t)
        {
            var f = t.format;
            double bpp = f == TextureFormat.DXT1 || f == TextureFormat.DXT1Crunched ? 0.5
                : f == TextureFormat.DXT5 || f == TextureFormat.DXT5Crunched || f == TextureFormat.BC7 || f == TextureFormat.Alpha8 ? 1
                : f == TextureFormat.RGBA4444 || f == TextureFormat.ARGB4444 || f == TextureFormat.RGB565 ? 2 : 4;
            double b = (double)t.width * t.height * bpp;
            return (long)(t.mipmapCount > 1 ? b * 4 / 3 : b);
        }
        static string Sum(IEnumerable<Texture> set)
        {
            int n = 0; long b = 0;
            foreach (var t in set) if (t) { n++; b += Bytes((Texture2D)t); }
            return "n=" + n + " MB=" + (b >> 20);
        }
        static string AllLoaded()
        {
            var formats = new SortedDictionary<string, long[]>();
            var all = new List<Texture>();
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (!MapImage(t)) continue;
                all.Add(t);
                string k = t.format + (t.mipmapCount > 1 ? "+mip" : "") + (t.isReadable ? "+readable" : "");
                if (!formats.TryGetValue(k, out var a)) formats[k] = a = new long[2];
                a[0]++; a[1] += Bytes(t);
            }
            var parts = new List<string>();
            foreach (var kv in formats) parts.Add(kv.Key + ":" + kv.Value[0] + ":" + (kv.Value[1] >> 20) + "MB");
            return Sum(all) + " [" + string.Join(" ", parts) + "]";
        }

        internal static string Begin()
        {
            renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            block = new MaterialPropertyBlock(); seen.Clear(); windows.Clear(); frames = 0; meshSource.Clear();
            foreach (var vd in UnityEngine.Object.FindObjectsByType<scrVisualDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (vd.meshRenderer && vd.spriteRenderer) meshSource[vd.meshRenderer] = vd.spriteRenderer;
            return "TEXUSE begin renderers=" + renderers.Length + " loaded " + AllLoaded();
        }
        // auto mode: every 10 s of song time log video memory and, with a record file, destroy images last used before the previous window
        static bool auto;
        static Dictionary<string, int> autoLast;
        static List<KeyValuePair<Texture2D, string>> autoTextures;
        static int autoWindow;
        static long autoDestroyed, autoDestroyedBytes;
        internal static string Auto(string path)
        {
            auto = true; autoWindow = 0; autoDestroyed = autoDestroyedBytes = 0; autoLast = null; autoTextures = null;
            if (path != "-")
            {
                autoLast = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var line in File.ReadAllLines(path))
                { int tab = line.IndexOf('	'); autoLast[line.Substring(tab + 1)] = int.Parse(line.Substring(0, tab)); }
                autoTextures = new List<KeyValuePair<Texture2D, string>>();
                foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>()) if (MapImage(t)) autoTextures.Add(new KeyValuePair<Texture2D, string>(t, Key(t)));
            }
            return "TEXUSE auto " + (autoLast == null ? "observe" : "free keys=" + autoLast.Count + " textures=" + autoTextures.Count) + " loaded " + AllLoaded();
        }
        static void AutoTick(float song)
        {
            int w = (int)(song / 10) * 10;
            if (w <= autoWindow) return;
            autoWindow = w;
            int n = 0; long bytes = 0; double ms = 0;
            if (autoLast != null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = autoTextures.Count - 1; i >= 0; i--)
                {
                    var t = autoTextures[i].Key;
                    if (autoLast.TryGetValue(autoTextures[i].Value, out int last) && last >= w - 10) continue;
                    if (t) { n++; bytes += Bytes(t); UnityEngine.Object.Destroy(t); }
                    autoTextures.RemoveAt(i);
                }
                ms = sw.Elapsed.TotalMilliseconds;
            }
            autoDestroyed += n; autoDestroyedBytes += bytes;
            Lg.I(string.Format("[texuse] auto w={0} destroyed n={1} MB={2} total n={3} MB={4} ms={5:F2} vramTotal={6:F0} dedicated={7:F0} shared={8:F0}",
                w, n, bytes >> 20, autoDestroyed, autoDestroyedBytes >> 20, ms, SystemMonitor.VramUsedMB, SystemMonitor.VramGameMB, SystemMonitor.SharedGameMB));
        }
        internal static void Sample()
        {
            if (auto) { var ac = scrConductor.instance; if (ac != null && ac.hasSongStarted) AutoTick((float)ac.songposition_minusi); }
            if (renderers == null) return;
            var c = scrConductor.instance; if (c == null) return;
            frames++;
            int w = (int)(c.songposition_minusi / 10) * 10;
            if (!windows.TryGetValue(w, out var set)) windows[w] = set = new HashSet<Texture>();
            foreach (var r in renderers)
            {
                if (r && r is SpriteMask mask && mask.gameObject.activeInHierarchy && mask.sprite)
                { var mt = mask.sprite.texture; if (mt && MapImage(mt)) { seen.Add(mt); set.Add(mt); } }
                if (!r || !r.isVisible) continue;
                if (meshSource.TryGetValue(r, out var src) && src && src.sprite)
                { var st = src.sprite.texture; if (st && MapImage(st)) { seen.Add(st); set.Add(st); } }
                Texture t = r is SpriteRenderer sr ? (sr.sprite ? sr.sprite.texture : null) : (r.sharedMaterial && r.sharedMaterial.HasProperty("_MainTex") ? r.sharedMaterial.mainTexture : null);
                if (t && MapImage(t)) { seen.Add(t); set.Add(t); }
                if (r.HasPropertyBlock())
                {
                    r.GetPropertyBlock(block);
                    var o = block.GetTexture("_MainTex");
                    if (o && MapImage(o)) { seen.Add(o); set.Add(o); }
                }
            }
        }
        internal static string End(string path)
        {
            var order = new List<int>(windows.Keys); order.Sort();
            // "<last window used>	<key>"; a key shared by several textures keeps the latest window.
            var keys = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var w in order) foreach (var t in windows[w]) if (t) keys[Key(t)] = w;
            var lines = new List<string>();
            foreach (var kv in keys) lines.Add(kv.Value + "	" + kv.Key);
            File.WriteAllLines(path, lines);
            var parts = new List<string>();
            foreach (var w in order) parts.Add(w + "s:" + Sum(windows[w]));
            string s = "TEXUSE end frames=" + frames + " used " + Sum(seen) + " keys=" + keys.Count + " windows " + string.Join(" | ", parts);
            renderers = null; seen.Clear(); windows.Clear();
            return s;
        }
        // Keys whose last use window is at or after minWindow.
        static HashSet<string> Needed(string path, int minWindow)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in File.ReadAllLines(path))
            {
                int tab = line.IndexOf('	');
                if (int.Parse(line.Substring(0, tab)) >= minWindow) set.Add(line.Substring(tab + 1));
            }
            return set;
        }
        static readonly HashSet<Texture> lowered = new HashSet<Texture>();
        // No picture change: only tells the video memory manager which textures may be evicted first.
        internal static string Prio(string path, int minWindow)
        {
            var keep = Needed(path, minWindow); var done = new List<Texture>(); int fail = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (!MapImage(t) || keep.Contains(Key(t)) || lowered.Contains(t)) continue;
                if (DxgiPriority.Set(t.GetNativeTexturePtr(), 0x28000000u) != 0) fail++;
                else { lowered.Add(t); done.Add(t); }
            }
            return "TEXUSE prio window=" + minWindow + " lowered " + Sum(done) + " total=" + lowered.Count + " fail=" + fail + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1");
        }
        internal static string Free(string path, int minWindow)
        {
            var keep = Needed(path, minWindow);
            var victims = new List<Texture2D>(); var kept = new List<Texture>();
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (!MapImage(t)) continue;
                if (keep.Contains(Key(t))) kept.Add(t); else victims.Add(t);
            }
            string before = Sum(victims.ToArray());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var t in victims) UnityEngine.Object.Destroy(t);
            return "TEXUSE free window=" + minWindow + " destroyed " + before + " kept " + Sum(kept) + " keepKeys=" + keep.Count + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F1");
        }
    }
}
#endif
