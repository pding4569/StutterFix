using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static class FloorLoadAudit
    {
        private const string Owner = "StutterFix.FloorLoadAudit";
        private static Harmony hooks;
        private static string pending;
        private static List<scrFloor> made;
        private static bool playOnly, applied;

        internal static void Command(string arg)
        {
            var words = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 1 && words[0] == "off") { Stop(); return; }
            if (words.Length == 1 && words[0] == "status")
            {
                Lg.I($"LOADY_DUMP_STATUS name={pending ?? "-"} waiting={(pending == null ? "-" : made == null ? "make" : applied ? "prep" : "aef")}");
                return;
            }
            if (words.Length == 2 && (words[0] == "dump" || words[0] == "play"))
            {
                var name = Label(words[1]);
                Install();
                pending = name;
                made = null;
                playOnly = words[0] == "play";
                applied = false;
                foreach (string stage in new[] { "make", "aef", "prep" }) File.Delete(FilePath(name, stage));
                Lg.I("LOADY_DUMP_ARM name=" + pending);
                return;
            }
            if (words.Length == 2 && words[0] == "now")
            {
                var lm = ADOBase.lm;
                Dump(Label(words[1]), "now", lm?.listFloors, lm);
                return;
            }
            if (words.Length == 4 && words[0] == "compare" &&
                (words[3] == "make" || words[3] == "aef" || words[3] == "prep" || words[3] == "now"))
            {
                Compare(Label(words[1]), Label(words[2]), words[3]);
                return;
            }
            throw new ArgumentException("floorload dump|play|now <name> | compare <a> <b> <make|aef|prep|now> | status | off");
        }

        private static string Label(string name)
        {
            if (name.Length > 64 || name.Length == 0 ||
                name.Any(c => !((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                               (c >= '0' && c <= '9') || c == '-' || c == '_')))
                throw new ArgumentException("floorload 이름에는 영문, 숫자, - 및 _만 사용");
            return name;
        }

        private static void Install()
        {
            if (hooks != null) return;
            hooks = new Harmony(Owner);
            try
            {
                hooks.Patch(AccessTools.Method(typeof(scrLevelMaker), "MakeLevel"),
                    finalizer: new HarmonyMethod(typeof(FloorLoadAudit), nameof(AfterMake)) { priority = Priority.Last });
                hooks.Patch(LoadYProfile.ApplyFloors,
                    finalizer: new HarmonyMethod(typeof(FloorLoadAudit), nameof(AfterAef))
                    {
                        priority = Priority.Last,
                        after = new[] { Main.Entry.Info.Id }
                    });
                hooks.Patch(LoadYProfile.Prep,
                    finalizer: new HarmonyMethod(typeof(FloorLoadAudit), nameof(AfterPrep))
                    {
                        priority = Priority.Last,
                        after = new[] { Main.Entry.Info.Id }
                    });
            }
            catch { Stop(); throw; }
        }

        internal static void Stop()
        {
            pending = null;
            made = null;
            playOnly = applied = false;
            hooks?.UnpatchAll(Owner);
            hooks = null;
        }

        public static void AfterMake(scrLevelMaker __instance, List<scrFloor> __result, Exception __exception)
        {
            if (pending == null || made != null || FfxReuse.Verifying || !ADOBase.customLevel ||
                (playOnly && !ExitFix.PlayStarting)) return;
            if (__exception != null || __result == null || __result.Count == 0)
            {
                Cancel("make_incomplete");
                return;
            }
            try
            {
                Dump(pending, "make", __result, __instance);
                made = __result;
            }
            catch (Exception ex) { Cancel(ex.ToString()); }
        }

        public static void AfterAef(List<scrFloor> __0, scrLevelMaker __2, Exception __exception)
        {
            if (pending == null || made == null || applied || FfxReuse.Verifying || !ReferenceEquals(made, __0) ||
                (playOnly && !ExitFix.PlayStarting)) return;
            if (__exception != null) { Cancel("aef_incomplete"); return; }
            string name = pending;
            try { Dump(name, "aef", __0, __2); }
            catch (Exception ex) { Cancel(ex.ToString()); return; }
            if (playOnly) applied = true;
            else ClearRequest();
        }

        public static void AfterPrep(List<scrFloor> __0, Exception __exception)
        {
            if (pending == null || !applied || !ExitFix.PlayStarting || !ReferenceEquals(made, __0)) return;
            if (__exception != null) { Cancel("prep_incomplete"); return; }
            try { Dump(pending, "prep", __0, ADOBase.lm); }
            catch (Exception ex) { Cancel(ex.ToString()); return; }
            ClearRequest();
        }

        private static void Cancel(string why)
        {
            Lg.I("LOADY_DUMP_ERROR name=" + pending + " " + why);
            ClearRequest();
        }

        private static void ClearRequest()
        {
            pending = null;
            made = null;
            playOnly = applied = false;
        }

        private static string FilePath(string name, string stage) =>
            Path.Combine(Main.Entry.Path, "floorload-" + name + "-" + stage + ".tsv");

        private static void Dump(string name, string stage, List<scrFloor> floors, scrLevelMaker lm)
        {
            if (floors == null || floors.Count == 0) throw new InvalidOperationException("floorload 타일 목록 없음");
            string path = FilePath(name, stage);
            // 재생 준비·맵 열기 구간은 자동 GC 가 꺼져 있다(StartHold/LoadGcHold). 그대로 효과 11만 개를 덤프하면 쓰레기가 하나도 안 치워져
            // 가상 메모리를 47GB 까지 쓰고 시스템 전체가 멈췄다(2026-12-17 두 번). 덤프하는 동안만 자동 GC 를 켠다.
            var gcMode = UnityEngine.Scripting.GarbageCollector.GCMode;
            try { UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Enabled; } catch { }
            var snapshot = new Snapshot(floors, lm);
            try
            {
                using (var writer = new StreamWriter(path + ".tmp", false, new UTF8Encoding(false)))
                    snapshot.Write(writer, stage);
                if (File.Exists(path)) File.Replace(path + ".tmp", path, null);
                else File.Move(path + ".tmp", path);
            }
            finally
            {
                if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
                try { GC.Collect(); UnityEngine.Scripting.GarbageCollector.GCMode = gcMode; } catch { }
            }
            Lg.I($"LOADY_DUMP name={name} stage={stage} floors={floors.Count} freeroam={snapshot.FreeFloors} effects={snapshot.Effects} depth_limited={snapshot.Limited} unreadable_meshes={snapshot.Unreadable} file={path}");
        }

        private static void Compare(string a, string b, string stage)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("floorload 서로 다른 덤프 이름을 지정");
            int rows = 0, differences = 0;
            string lastLeft = null, lastRight = null;
            using (var left = File.OpenText(FilePath(a, stage)))
            using (var right = File.OpenText(FilePath(b, stage)))
            {
                if (left.ReadLine() != "floorload-v1\t" + stage || right.ReadLine() != "floorload-v1\t" + stage)
                    throw new InvalidDataException("floorload 덤프 형식이나 단계가 다름");
                string l, r;
                while (true)
                {
                    l = left.ReadLine();
                    r = right.ReadLine();
                    if (l == null && r == null) break;
                    lastLeft = l;
                    lastRight = r;
                    rows++;
                    if (string.Equals(l, r, StringComparison.Ordinal)) continue;
                    if (++differences <= 12)
                        Lg.I($"LOADY_DIFF stage={stage} row={rows} {Difference(l, r)}");
                }
            }
            Lg.I($"LOADY_COMPARE stage={stage} a={a} b={b} rows={rows} differences={differences}");
            if (differences != 0 || rows < 2 || lastLeft != "complete" || lastRight != "complete")
                throw new InvalidDataException("floorload 대조 실패");
        }

        private static string Difference(string left, string right)
        {
            var l = left?.Split('\t') ?? Array.Empty<string>();
            var r = right?.Split('\t') ?? Array.Empty<string>();
            int column = 0;
            while (column < l.Length && column < r.Length && l[column] == r[column]) column++;
            return $"tile={(l.Length > 0 ? l[0] : "-")} part={(l.Length > 1 ? l[1] : "-")} column={column + 1} " +
                $"a={(column < l.Length ? l[column] : "-")} b={(column < r.Length ? r[column] : "-")}";
        }

        private sealed class Snapshot
        {
            private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
            private static readonly string[] textureKeys = { "_MainTex", "_TileTex", "_PerlinTex", "_IconTex", "_IconOutlineTex" };
            private static readonly string[] floatKeys = { "_Alpha", "_TileScale", "_TextureRatio", "_ShadowTune", "_Sprite", "_IconAngle", "_IconFlipped" };
            private static readonly string[] colorKeys = { "_Color", "_ShadowColor", "_IconColor" };
            private readonly List<scrFloor> floors;
            private readonly int mainCount;
            private readonly List<(scrFloor Parent, int Start, int Count)> areas = new List<(scrFloor, int, int)>();
            private readonly ffxPlusBase[][] effects;
            private readonly Dictionary<UnityEngine.Object, string> ids = new Dictionary<UnityEngine.Object, string>(FfxReuse.RefEq<UnityEngine.Object>.I);
            private readonly Dictionary<LevelEvent, string> eventDigests = new Dictionary<LevelEvent, string>(FfxReuse.RefEq<LevelEvent>.I);
            private readonly Dictionary<Type, FieldInfo[]> fields = new Dictionary<Type, FieldInfo[]>();
            private readonly Dictionary<Mesh, string> meshes = new Dictionary<Mesh, string>(FfxReuse.RefEq<Mesh>.I);
            private readonly Dictionary<Material, string> materials = new Dictionary<Material, string>(FfxReuse.RefEq<Material>.I);
            private readonly HashSet<object> path = new HashSet<object>(FfxReuse.RefEq<object>.I);
            private readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
            internal int Effects, Limited, Unreadable;
            internal int FreeFloors => floors.Count - mainCount;

            internal Snapshot(List<scrFloor> mainFloors, scrLevelMaker maker)
            {
                floors = new List<scrFloor>(mainFloors);
                mainCount = mainFloors.Count;
                if (maker && maker.listFreeroam != null)
                {
                    var primary = new HashSet<scrFloor>(mainFloors, FfxReuse.RefEq<scrFloor>.I);
                    foreach (var area in maker.listFreeroam)
                    {
                        if (area == null || !area.parentFloor || !primary.Contains(area.parentFloor)) continue;
                        areas.Add((area.parentFloor, floors.Count, area.listFloors.Count));
                        floors.AddRange(area.listFloors);
                    }
                }
                effects = new ffxPlusBase[floors.Count][];
                for (int i = 0; i < floors.Count; i++)
                {
                    var floor = floors[i];
                    if (!floor) continue;
                    ids[floor] = "floor:" + i;
                    ids[floor.gameObject] = "floor-object:" + i;
                    ids[floor.transform] = "floor-transform:" + i;
                    var all = FfxReuse.GoGets<ffxPlusBase>(floor.gameObject);
                    effects[i] = all;
                    for (int j = 0; j < all.Length; j++)
                        if (all[j]) ids[all[j]] = $"effect:{i}:{j}";
                }
            }

            internal void Write(StreamWriter w, string stage)
            {
                w.WriteLine("floorload-v1\t" + stage);
                w.WriteLine($"floors\t{mainCount}\t{FreeFloors}");
                foreach (var area in areas) WriteRow(w, "freeroam", area.Parent, area.Start, area.Count);
                for (int i = 0; i < floors.Count; i++)
                {
                    var f = floors[i];
                    if (!f) { w.WriteLine(i + "\tmissing"); continue; }
                    var t = f.transform;
                    WriteRow(w, i + "\ttransform", f.name, f.enabled, f.gameObject.activeSelf, f.gameObject.activeInHierarchy,
                        t.GetSiblingIndex(), t.parent, t.localPosition, t.localRotation, t.localScale, t.position, t.rotation);
                    WriteFields(w, i + "\tfloor", f, typeof(ADOBase));
                    var floorRenderer = f.floorRenderer;
                    Renderer(w, i + "\trenderer", floorRenderer ? floorRenderer.renderer : null,
                        floorRenderer ? floorRenderer.material : null);
                    Renderer(w, i + "\ticon", f.iconsprite);
                    Renderer(w, i + "\toutline", f.outlineSprite);
                    Renderer(w, i + "\ttopglow", f.topGlow);
                    Renderer(w, i + "\tbottomglow", f.bottomGlow);
                    if (f.floorRenderer is FloorMeshRenderer r && r.floorMesh)
                    {
                        var mesh = r.floorMesh;
                        var filter = mesh.GetComponent<MeshFilter>();
                        var polygon = r.polygonCollider;
                        var points = new List<Vector2[]>();
                        if (polygon)
                            for (int j = 0; j < polygon.pathCount; j++) points.Add(polygon.GetPath(j));
                        WriteRow(w, i + "\tmesh", mesh.cacheKey, mesh._length, mesh._width, mesh._isSprite, mesh._isHexagon,
                            mesh._useFInset2, mesh._angle0, mesh._angle1, mesh._curvaturePoints,
                            filter ? filter.sharedMesh : null, polygon ? (bool?)polygon.enabled : null, points);
                    }
                    var all = effects[i];
                    w.WriteLine(i + "\teffect_count\t" + all.Length);
                    for (int j = 0; j < all.Length; j++)
                    {
                        var effect = all[j];
                        string row = i + "\teffect:" + j;
                        if (!effect) { w.WriteLine(row + "\tmissing"); continue; }
                        Effects++;
                        WriteRow(w, row, effect.GetType().FullName, effect.enabled, effect.gameObject, effect.gameObject.activeSelf);
                        WriteFields(w, row, effect, typeof(MonoBehaviour));
                        if ((Effects & 4095) == 0 && GC.GetTotalMemory(false) > 4L << 30) GC.Collect();
                    }
                }
                if (stage == "prep") WriteRow(w, "vfx_schedule", scrVfxPlus.instance.effects);
                w.WriteLine($"coverage\t{Limited}\t{Unreadable}");
                w.WriteLine("complete");
            }

            private FieldInfo[] Fields(Type t, Type stop)
            {
                if (fields.TryGetValue(t, out var found)) return found;
                var all = new List<FieldInfo>();
                for (var b = t; b != null && b != stop && b != typeof(object) && b != typeof(ValueType); b = b.BaseType)
                    all.AddRange(b.GetFields(Instance));
                found = all.OrderBy(f => f.DeclaringType.FullName, StringComparer.Ordinal)
                    .ThenBy(f => f.Name, StringComparer.Ordinal).ToArray();
                fields.Add(t, found);
                return found;
            }

            private void WriteFields(StreamWriter w, string row, object target, Type stop)
            {
                var value = new StringBuilder();
                value.Append(row);
                foreach (var field in Fields(target.GetType(), stop))
                {
                    value.Append('\t').Append(field.DeclaringType.Name).Append('.').Append(field.Name).Append('=')
                        .Append(Digest(field.GetValue(target)));
                }
                w.WriteLine(value);
            }

            private void Renderer(StreamWriter w, string row, Renderer renderer, Material mat = null)
            {
                if (!renderer) { w.WriteLine(row + "\tmissing"); return; }
                var shared = renderer.sharedMaterials;
                WriteRow(w, row, renderer.GetType().Name, renderer.enabled, renderer.gameObject.activeSelf,
                    renderer.transform.localPosition, renderer.transform.localRotation, renderer.transform.localScale,
                    renderer.sortingLayerID, renderer.sortingOrder, mat, shared);
                renderer.GetPropertyBlock(block);
                WriteBlock(w, row + ".block");
                if (renderer.HasPropertyBlock())
                    for (int i = 0; i < shared.Length; i++)
                    {
                        renderer.GetPropertyBlock(block, i);
                        WriteBlock(w, row + ".block:" + i);
                    }
                if (renderer is SpriteRenderer sr)
                    WriteRow(w, row + ".sprite", sr.sprite, sr.color, sr.flipX, sr.flipY, sr.size, sr.drawMode);
            }

            private void WriteBlock(StreamWriter w, string row)
            {
                if (block.isEmpty) return;
                var values = new List<object>();
                foreach (var key in textureKeys)
                {
                    int id = Shader.PropertyToID(key);
                    if (block.HasTexture(id)) { values.Add(key); values.Add(block.GetTexture(id)); }
                }
                foreach (var key in floatKeys)
                {
                    int id = Shader.PropertyToID(key);
                    if (block.HasFloat(id)) { values.Add(key); values.Add(block.GetFloat(id)); }
                    if (block.HasInt(id)) { values.Add(key); values.Add(block.GetInt(id)); }
                }
                foreach (var key in colorKeys)
                {
                    int id = Shader.PropertyToID(key);
                    if (block.HasVector(id)) { values.Add(key); values.Add(block.GetVector(id)); }
                }
                WriteRow(w, row, values);
            }

            private void WriteRow(StreamWriter w, string key, params object[] values)
            {
                w.Write(key);
                foreach (var value in values)
                {
                    w.Write('\t');
                    w.Write(Digest(value));
                }
                w.WriteLine();
            }

            private readonly StringBuilder digestBuffer = new StringBuilder(4096);
            private string Digest(object value)
            {
                // 필드마다 새로 만들지 않고 하나를 다시 쓴다(안쪽 Value 는 Digest 를 부르지 않음)
                digestBuffer.Length = 0;
                Value(digestBuffer, value, 0);
                return Hash(digestBuffer);
            }

            private static string Hash(StringBuilder text)
            {
                ulong hash = 14695981039346656037UL;
                for (int i = 0; i < text.Length; i++) hash = unchecked((hash ^ text[i]) * 1099511628211UL);
                return hash.ToString("X16", Inv);
            }

            private static void Token(StringBuilder s, string token) => s.Append(token.Length).Append(':').Append(token);

            private void Value(StringBuilder s, object value, int depth)
            {
                if (value == null) { s.Append('n'); return; }
                if (value is UnityEngine.Object obj) { UnityValue(s, obj); return; }
                var type = value.GetType();
                Token(s, type.FullName);
                if (value is string str) { Token(s, str); return; }
                if (value is float f) { s.Append(BitConverter.SingleToInt32Bits(f)).Append(';'); return; }
                if (value is double d) { s.Append(BitConverter.DoubleToInt64Bits(d)).Append(';'); return; }
                if (type.IsPrimitive || type.IsEnum || value is decimal)
                {
                    Token(s, Convert.ToString(value, Inv));
                    return;
                }
                if (value is IntPtr || value is UIntPtr) { s.Append("ptr"); return; }
                if (value is Type reflected) { Token(s, reflected.FullName ?? reflected.Name); return; }
                if (value is AnimationCurve curve)
                {
                    Value(s, curve.preWrapMode, depth);
                    Value(s, curve.postWrapMode, depth);
                    Value(s, curve.keys, depth);
                    return;
                }
                if (value is Gradient gradient)
                {
                    Value(s, gradient.mode, depth);
                    Value(s, gradient.colorKeys, depth);
                    Value(s, gradient.alphaKeys, depth);
                    return;
                }
                if (depth == 8) { Limited++; s.Append("depth"); return; }
                if (!type.IsValueType && !path.Add(value)) { s.Append("cycle"); return; }
                try
                {
                    if (value is LevelEvent ev)
                    {
                        if (!eventDigests.TryGetValue(ev, out string digest))
                        {
                            var contents = new StringBuilder();
                            Value(contents, ev.floor, depth + 1);
                            Value(contents, ev.eventType, depth + 1);
                            Value(contents, ev.active, depth + 1);
                            Value(contents, ev.GetData(), depth + 1);
                            Value(contents, ev.disabled, depth + 1);
                            eventDigests.Add(ev, digest = Hash(contents));
                        }
                        s.Append(digest);
                    }
                    else if (value is Delegate del)
                    {
                        foreach (var target in del.GetInvocationList())
                        {
                            Token(s, target.Method.DeclaringType?.FullName ?? "");
                            Token(s, target.Method.ToString());
                            Value(s, target.Target, depth + 1);
                        }
                    }
                    else if (value is IDictionary dictionary)
                    {
                        foreach (DictionaryEntry entry in dictionary)
                        {
                            Value(s, entry.Key, depth + 1);
                            Value(s, entry.Value, depth + 1);
                        }
                    }
                    else if (value is IList || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>)))
                    {
                        var list = (IEnumerable)value;
                        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
                        {
                            var unordered = new List<string>();
                            foreach (var item in list)
                            {
                                var element = new StringBuilder();
                                Value(element, item, depth + 1);
                                unordered.Add(element.ToString());
                            }
                            unordered.Sort(StringComparer.Ordinal);
                            foreach (var item in unordered) Token(s, item);
                        }
                        else foreach (var item in list) Value(s, item, depth + 1);
                    }
                    else
                    {
                        foreach (var field in Fields(type, typeof(object)))
                            Value(s, field.GetValue(value), depth + 1);
                    }
                }
                finally { if (!type.IsValueType) path.Remove(value); }
            }

            private void UnityValue(StringBuilder s, UnityEngine.Object obj)
            {
                Token(s, obj.GetType().FullName);
                if (!obj) { s.Append("destroyed"); return; }
                if (ids.TryGetValue(obj, out string id)) { Token(s, id); return; }
                if (obj is Material material)
                {
                    if (!materials.TryGetValue(material, out var digest))
                    {
                        var b = new StringBuilder();
                        if (material.shader) Token(b, material.shader.name);
                        Value(b, material.renderQueue, 0);
                        Value(b, material.shaderKeywords.OrderBy(k => k, StringComparer.Ordinal).ToArray(), 0);
                        foreach (var key in textureKeys)
                            if (material.HasProperty(key)) { Token(b, key); Value(b, material.GetTexture(key), 0); }
                        foreach (var key in floatKeys)
                            if (material.HasProperty(key)) { Token(b, key); Value(b, material.GetFloat(key), 0); }
                        foreach (var key in colorKeys)
                            if (material.HasProperty(key)) { Token(b, key); Value(b, material.GetColor(key), 0); }
                        if (material.HasProperty("_UV2Offset")) Value(b, material.GetVector("_UV2Offset"), 0);
                        materials.Add(material, digest = materials.Count.ToString(Inv) + ":" + Hash(b));
                    }
                    Token(s, digest);
                }
                else if (obj is Mesh mesh)
                {
                    if (!meshes.TryGetValue(mesh, out var digest))
                    {
                        var b = new StringBuilder();
                        Value(b, mesh.bounds, 0);
                        Value(b, mesh.vertexCount, 0);
                        Value(b, mesh.subMeshCount, 0);
                        if (mesh.isReadable)
                        {
                            Value(b, mesh.vertices, 0);
                            Value(b, mesh.uv, 0);
                            Value(b, mesh.normals, 0);
                            Value(b, mesh.tangents, 0);
                            Value(b, mesh.colors32, 0);
                            for (int i = 0; i < mesh.subMeshCount; i++)
                            {
                                Value(b, mesh.GetTopology(i), 0);
                                Value(b, mesh.GetIndices(i), 0);
                            }
                        }
                        else { Unreadable++; b.Append("unreadable"); }
                        meshes.Add(mesh, digest = meshes.Count.ToString(Inv) + ":" + Hash(b));
                    }
                    Token(s, digest);
                }
                else if (obj is Component component) TransformPath(s, component.transform);
                else if (obj is GameObject go) TransformPath(s, go.transform);
                else
                {
                    Token(s, obj.name);
                    if (obj is Texture texture)
                    {
                        Value(s, texture.width, 0);
                        Value(s, texture.height, 0);
                        Value(s, texture.filterMode, 0);
                        Value(s, texture.wrapModeU, 0);
                        Value(s, texture.wrapModeV, 0);
                        Value(s, texture.anisoLevel, 0);
                    }
                    if (obj is Sprite sprite) { Value(s, sprite.rect, 0); Value(s, sprite.texture, 0); }
                }
            }

            private static void TransformPath(StringBuilder s, Transform t)
            {
                for (; t; t = t.parent)
                {
                    Token(s, t.name);
                    // The order of unrelated scene roots may vary between cold processes.
                    if (t.parent) s.Append('#').Append(t.GetSiblingIndex());
                }
            }
        }
    }
}
