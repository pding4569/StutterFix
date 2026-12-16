#if AUTOTEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace StutterFix
{
    internal static class DecoLoadAudit
    {
        private static string label;
        private static bool dump;
        private static string lastResult;

        internal static void Install(Harmony harmony)
        {
            var target = AccessTools.Method(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) });
            harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(DecoLoadAudit), nameof(Begin)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(DecoLoadAudit), nameof(End)) { priority = Priority.Last });
        }

        internal static void Stop()
        {
            label = null;
            lastResult = null;
        }

        private static string DumpPath(string name)
        {
            if (name.Length == 0 || name.Length > 48 || name.Any(c => !(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '-' && c != '_'))
                throw new ArgumentException("decoload label: a-z, 0-9, - 또는 _ (1~48자)");
            return Path.Combine(Main.Entry.Path, "decoload-" + name + ".tsv");
        }

        internal static void Command(string arg)
        {
            var args = arg.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 2 && (args[0] == "dump" || args[0] == "time"))
            {
                if (label != null) throw new InvalidOperationException("이전 decoload 요청을 기다리는 중");
                string path = DumpPath(args[1]);
                dump = args[0] == "dump";
                if (dump) File.Delete(path);
                label = args[1];
                lastResult = null;
                return;
            }
            if (args.Length == 1 && args[0] == "check")
            {
                if (label != null || lastResult != "ok")
                    throw new InvalidOperationException("decoload: " + (lastResult ?? "맵 열기 기록 없음"));
                return;
            }
            if (args.Length == 2 && args[0] == "edit")
            {
                EditAndDump(args[1]);
                return;
            }
            if (args.Length == 3 && args[0] == "compare")
            {
                using var before = File.ReadLines(DumpPath(args[1])).GetEnumerator();
                using var after = File.ReadLines(DumpPath(args[2])).GetEnumerator();
                int rows = 0;
                string last = null;
                while (before.MoveNext())
                {
                    rows++;
                    string candidate = after.MoveNext() ? after.Current : "<EOF>";
                    if (before.Current != candidate)
                        throw new InvalidOperationException($"decoload diff row={rows}: {before.Current} / {candidate}");
                    last = before.Current;
                }
                if (after.MoveNext() || rows < 5 || last != "end") throw new InvalidOperationException("decoload 행 수 불일치 또는 미완료 덤프");
                Lg.I($"DECOLOAD_COMPARE equal {args[1]} {args[2]} rows={rows}");
                return;
            }
            throw new ArgumentException("decoload dump|time|edit <label>, decoload check, decoload compare <before> <after>");
        }

        private static void EditAndDump(string name)
        {
            string path = DumpPath(name);
            var editor = ADOBase.editor;
            var game = ADOBase.customLevel;
            if (editor == null || game == null || !ADOBase.isEditingLevel || editor.playMode)
                throw new InvalidOperationException("decoload edit: 사용자 맵 편집 상태 필요");

            var manager = game.decManager;
            var deco = manager.allDecorations.FirstOrDefault(d => d is scrVisualDecoration && d.decType == DecorationType.Image
                && !d.useHitbox && d.sourceLevelEvent is LevelEvent e && !e.isFake && e.eventType == LevelEventType.AddDecoration
                && e["tag"] is string && string.IsNullOrEmpty(e.GetString("components"))
                && !string.IsNullOrEmpty(e.GetString("decorationImage"))
                && manager.imageHolder.customSprites.TryGetValue(e.GetString("decorationImage"), out var sprite) && sprite != null);
            if (deco == null) throw new InvalidOperationException("decoload edit: 이미지가 로드된 편집용 표본 장식 없음");
            var source = deco.sourceLevelEvent;
            object old = source["tag"];
            string changed = "sf-loadw-audit-tag";
            while (manager.taggedDecorations.ContainsKey(changed) || (deco.tags != null && deco.tags.Contains(changed))) changed += "-x";

            File.Delete(path);
            try
            {
                source["tag"] = changed;
                editor.UpdateDecorationObject(source);
                if (deco.tags == null || !deco.tags.SetEquals(new[] { changed }))
                    throw new InvalidOperationException("decoload edit: 수정한 태그가 Setup에 반영되지 않음");
                using var snapshot = new Snapshot(game);
                string hash = snapshot.Save(path);
                Lg.I($"DECOLOAD_EDIT {name} index={game.decorations.IndexOf(source)} sha256={hash}");
            }
            finally
            {
                source["tag"] = old;
                editor.UpdateDecorationObject(source);
                if (manager.taggedDecorations.TryGetValue(changed, out var added) && added.Count == 0)
                    manager.taggedDecorations.Remove(changed);
            }
        }

        private sealed class Capture
        {
            internal string Label;
            internal bool Dump;
            internal long Start;
        }

        private static void Begin(scnGame __instance, bool reloadDecorations, out Capture __state)
        {
            __state = null;
            if (label == null || !reloadDecorations || ADOBase.isLevelEditor || __instance != ADOBase.customLevel) return;
            __state = new Capture { Label = label, Dump = dump, Start = Stopwatch.GetTimestamp() };
            label = null;
        }

        private static void End(scnGame __instance, Capture __state, Exception __exception)
        {
            if (__state == null) return;
            double elapsed = (Stopwatch.GetTimestamp() - __state.Start) * 1000.0 / Stopwatch.Frequency;
            double wait = DecoBatch.WaitTicks * 1000.0 / Stopwatch.Frequency;
            try
            {
                if (__exception != null) throw new InvalidOperationException("UpdateDecorationObjects 실패", __exception);
                var manager = __instance.decManager;
                int count = manager.allDecorations.Count;
                if (count == 0) throw new InvalidOperationException("장식이 0개라 비교 불가");
                Lg.I(FormattableString.Invariant($"DECOLOAD_TIME {__state.Label} count={count} ms={elapsed:F3} wait_ms={wait:F3} batches={DecoBatch.Batches} batched={DecoBatch.Batched} ahead={DecoBatch.PreparedAhead} ready={DecoBatch.ReadyAhead} leftovers={DecoBatch.Leftover} blend_hits={DecoLoadBlend.ShaderHits} blend_writes={DecoLoadBlend.MaterialWrites}"));
                if (__state.Dump)
                {
                    using var snapshot = new Snapshot(__instance);
                    string hash = snapshot.Save(DumpPath(__state.Label));
                    Lg.I($"DECOLOAD_HASH {__state.Label} sha256={hash} count={count}");
                }
                lastResult = "ok";
            }
            catch (Exception ex)
            {
                lastResult = ex.ToString();
                Lg.I($"DECOLOAD_ERROR {__state.Label} {lastResult}");
            }
        }

        private sealed class Snapshot : IDisposable
        {
            private static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            private static readonly string[] ColliderProperties = {
                "enabled", "isTrigger", "offset", "size", "radius", "direction", "edgeRadius", "points",
                "autoTiling", "density", "usedByEffector", "shapeCount", "sharedMaterial"
            };
            private static readonly FieldInfo TextureIndex = AccessTools.Field(typeof(scrDecorationManager), "decorationsWithSameTexture");
            private static readonly FieldInfo PendingTiling = AccessTools.Field(typeof(scrDecorationManager), "textureKeysToUpdate");
            private static readonly FieldInfo PendingMasks = AccessTools.Field(typeof(scrDecorationManager), "decorationsToUpdateAlphaMaskCache");
            private readonly Dictionary<Type, FieldInfo[]> fields = new Dictionary<Type, FieldInfo[]>();
            private readonly Dictionary<LevelEvent, int> sourceIndices = new Dictionary<LevelEvent, int>();
            private readonly Dictionary<Object, int> assets = new Dictionary<Object, int>();
            private readonly List<(int Asset, int Id, string Name, string Shader, int Queue, string[] Keywords, string PropertyHash)> materials
                = new List<(int, int, string, string, int, string[], string)>();
            private readonly MaterialPropertyBlock block = new MaterialPropertyBlock();
            private readonly SHA256 sha = SHA256.Create();
            private readonly MemoryStream row = new MemoryStream(4096);
            private readonly BinaryWriter data;
            private readonly scnGame game;

            internal Snapshot(scnGame game)
            {
                this.game = game;
                data = new BinaryWriter(row);
                for (int i = 0; i < game.decorations.Count; i++)
                    if (game.decorations[i] != null) sourceIndices.TryAdd(game.decorations[i], i);
            }

            public void Dispose()
            {
                data.Dispose();
                sha.Dispose();
            }

            private static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", "");

            private string rawDir;
            internal string Save(string path)
            {
                rawDir = File.Exists(Path.Combine(Path.GetDirectoryName(path), "decoload-raw.txt")) ? path + ".raw" : null;
                if (rawDir != null) Directory.CreateDirectory(rawDir);
                const string version = "decoload-v3";
                using (var file = File.OpenRead(game.levelPath))
                using (var output = new StreamWriter(path, false, new UTF8Encoding(false)))
                {
                    output.WriteLine(version + "\t" + Hex(sha.ComputeHash(file)));
                    var manager = game.decManager;
                    output.WriteLine("count\t" + manager.allDecorations.Count + "\t" + manager.transform.childCount);
                    for (int i = 0; i < manager.allDecorations.Count; i++)
                    {
                        var decoration = manager.allDecorations[i];
                        UnityObject(decoration);
                        Value(decoration ? decoration.sourceLevelEvent : null);
                        var collider = decoration ? decoration.activeCollider : null;
                        Value(collider && manager.hitboxCollidersToDecorations.TryGetValue(collider, out var owner) ? owner : null);
                        WriteRow(output, "list", i);
                    }
                    for (int i = 0; i < manager.transform.childCount; i++)
                    {
                        TransformState(manager.transform.GetChild(i));
                        WriteRow(output, "sibling", i);
                    }
                    Value(manager.taggedDecorations);
                    Value(TextureIndex.GetValue(manager));
                    Value(manager.hitboxEventTags);
                    Value(manager.hitboxEventTagDecorations);
                    Value(SpriteAlphaMaskUtils.doRefreshMaskCache);
                    Value(PendingTiling.GetValue(manager));
                    Value(PendingMasks.GetValue(manager));
                    WriteRow(output, "indices", 0);
                    int spriteIndex = 0;
                    foreach (var entry in manager.imageHolder.customSprites.OrderBy(e => e.Key, StringComparer.Ordinal))
                    {
                        Value(entry.Key);
                        Value(entry.Value);
                        WriteRow(output, "sprite-cache", spriteIndex++);
                    }
                    WriteMaterialRanks(output);
                    output.WriteLine("end");
                }
                using var completed = File.OpenRead(path);
                return Hex(sha.ComputeHash(completed));
            }

            private void WriteRow(StreamWriter output, string group, int index)
            {
                if (rawDir != null && group == "sibling") File.WriteAllBytes(Path.Combine(rawDir, index + ".bin"), row.ToArray());
                output.WriteLine(FormattableString.Invariant($"{group}\t{index}\t{Hex(sha.ComputeHash(row.GetBuffer(), 0, (int)row.Length))}"));
                row.SetLength(0);
            }

            private void TransformState(Transform t)
            {
                var go = t.gameObject;
                data.Write(go.name);
                data.Write(go.tag);
                data.Write(go.layer);
                data.Write(go.activeSelf);
                data.Write(go.activeInHierarchy);
                data.Write(t.GetSiblingIndex());
                Value(t.localPosition); Value(t.localRotation); Value(t.localScale);
                Value(t.position); Value(t.rotation); Value(t.lossyScale);
                var components = go.GetComponents<Component>();
                data.Write(components.Length);
                foreach (var component in components)
                {
                    data.Write(component ? component.GetType().FullName : "");
                    if (component is Renderer renderer) RendererState(renderer);
                    if (component is Behaviour behaviour) data.Write(behaviour.enabled);
                    if (component is MonoBehaviour script) Fields(script, 0);
                    if (component is MeshFilter meshFilter) UnityObject(meshFilter.sharedMesh);
                    if (component is Collider2D collider)
                    {
                        foreach (string name in ColliderProperties)
                            Value(collider.GetType().GetProperty(name)?.GetValue(collider));
                    }
                }
                data.Write(t.childCount);
                for (int i = 0; i < t.childCount; i++) TransformState(t.GetChild(i));
            }

            private void RendererState(Renderer r)
            {
                data.Write(r.enabled); data.Write(r.forceRenderingOff);
                data.Write(r.sortingLayerID); data.Write(r.sortingOrder); data.Write(r.rendererPriority);
                data.Write(r.renderingLayerMask); data.Write((int)r.shadowCastingMode); data.Write(r.receiveShadows);
                data.Write((int)r.lightProbeUsage); data.Write((int)r.reflectionProbeUsage);
                if (!(r is ParticleSystemRenderer)) Value(r.localBounds);   // 파티클 경계는 시뮬레이션 시간에 따라 판마다 다름(같은 방식 두 번 열기도 다름)
                if (r is SpriteRenderer sprite)
                {
                    UnityObject(sprite.sprite); Value(sprite.color); Value(sprite.size);
                    Value(sprite.drawMode); Value(sprite.maskInteraction); Value(sprite.spriteSortPoint);
                    data.Write(sprite.flipX); data.Write(sprite.flipY);
                }
                if (r is SpriteMask mask)
                {
                    UnityObject(mask.sprite);
                    data.Write(mask.isCustomRangeActive); data.Write(mask.alphaCutoff);
                    data.Write(mask.frontSortingLayerID); data.Write(mask.frontSortingOrder);
                    data.Write(mask.backSortingLayerID); data.Write(mask.backSortingOrder);
                }
                var materials = r.sharedMaterials;
                data.Write(materials.Length);
                r.GetPropertyBlock(block);
                foreach (var m in materials)
                {
                    UnityObject(m);
                    BlockState(m);
                }
                for (int i = 0; i < materials.Length; i++)
                {
                    r.GetPropertyBlock(block, i);
                    BlockState(materials[i]);
                }
            }

            private void BlockState(Material material)
            {
                data.Write(block.isEmpty);
                if (block.isEmpty || !material || !material.shader) return;
                var shader = material.shader;
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                {
                    int id = shader.GetPropertyNameId(i);
                    Optional(block.HasFloat(id), () => block.GetFloat(id));
                    Optional(block.HasInteger(id), () => block.GetInteger(id));
                    Optional(block.HasVector(id), () => block.GetVector(id));
                    Optional(block.HasColor(id), () => block.GetColor(id));
                    Optional(block.HasTexture(id), () => block.GetTexture(id));
                    if (shader.GetPropertyType(i) == UnityEngine.Rendering.ShaderPropertyType.Texture)
                    {
                        int st = Shader.PropertyToID(shader.GetPropertyName(i) + "_ST");
                        Optional(block.HasVector(st), () => block.GetVector(st));
                    }
                }
            }

            private void Optional(bool present, Func<object> read)
            {
                data.Write(present);
                if (present) Value(read());
            }

            private void WriteMaterialRanks(StreamWriter output)
            {
                // The asset index links this row to its references in decoration/sibling order.
                // Only the relative order of the observed live IDs is comparable across loads.
                var ranks = materials.Select(m => m.Id).OrderBy(id => id)
                    .Select((id, rank) => (id, rank)).ToDictionary(m => m.id, m => m.rank);
                foreach (var m in materials)
                    output.WriteLine(FormattableString.Invariant($"material\t{m.Asset}\t{ranks[m.Id]}\t{Escape(m.Name)}\t{Escape(m.Shader)}\t{m.Queue}\t{Escape(string.Join(",", m.Keywords))}\t{m.PropertyHash}"));
            }

            private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");

            private void MaterialState(Material m, int asset, string name)
            {
                var shader = m.shader;
                string shaderName = shader ? shader.name : "";
                int queue = m.renderQueue;
                data.Write(shaderName);
                data.Write(queue); data.Write(m.enableInstancing); data.Write(m.doubleSidedGI);
                data.Write(m.GetTag("RenderType", false));
                Value(m.globalIlluminationFlags);
                var keywords = m.shaderKeywords;
                Array.Sort(keywords, StringComparer.Ordinal);
                Value(keywords);
                for (int i = 0; i < m.passCount; i++)
                {
                    string pass = m.GetPassName(i);
                    data.Write(pass); data.Write(m.GetShaderPassEnabled(pass));
                }
                int firstProperty = (int)row.Position;
                int propertyCount = shader ? shader.GetPropertyCount() : 0;
                for (int i = 0; i < propertyCount; i++)
                {
                    int id = shader.GetPropertyNameId(i);
                    data.Write(shader.GetPropertyName(i));
                    switch (shader.GetPropertyType(i))
                    {
                        case UnityEngine.Rendering.ShaderPropertyType.Color: Value(m.GetColor(id)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Vector: Value(m.GetVector(id)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Float:
                        case UnityEngine.Rendering.ShaderPropertyType.Range: data.Write(m.GetFloat(id)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Int: data.Write(m.GetInteger(id)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Texture:
                            UnityObject(m.GetTexture(id)); Value(m.GetTextureOffset(id)); Value(m.GetTextureScale(id)); break;
                    }
                }
                string propertyHash = Hex(sha.ComputeHash(row.GetBuffer(), firstProperty, (int)row.Position - firstProperty));
                materials.Add((asset, m.GetInstanceID(), name, shaderName, queue, keywords, propertyHash));
            }

            private void UnityObject(Object obj)
            {
                data.Write(obj != null);
                if (obj == null) return;
                data.Write(obj.GetType().FullName);
                if (obj is Component component)
                {
                    ObjectPath(component.transform);
                    data.Write(Array.IndexOf(component.GetComponents(component.GetType()), component));
                    return;
                }
                if (obj is GameObject go) { ObjectPath(go.transform); return; }
                if (assets.TryGetValue(obj, out int index)) { data.Write(index); data.Write(false); return; }
                index = assets.Count;
                assets.Add(obj, index);
                data.Write(index);
                data.Write(true);
                string name = obj.name;
                data.Write(name);
                data.Write((int)obj.hideFlags);
                switch (obj)
                {
                    case Material m: MaterialState(m, index, name); break;
                    case Sprite sprite:
                        UnityObject(sprite.texture); Value(sprite.rect); Value(sprite.pivot);
                        Value(sprite.border); Value(sprite.bounds); data.Write(sprite.pixelsPerUnit); break;
                    case Texture t:
                        data.Write(t.width); data.Write(t.height); data.Write(t.mipmapCount); Value(t.graphicsFormat);
                        Value(t.filterMode); Value(t.wrapModeU); Value(t.wrapModeV); Value(t.wrapModeW);
                        data.Write(t.anisoLevel); data.Write(t.mipMapBias); break;
                    case Mesh mesh: data.Write(mesh.vertexCount); data.Write(mesh.subMeshCount); Value(mesh.bounds); break;
                    case PhysicsMaterial2D physics: data.Write(physics.friction); data.Write(physics.bounciness); break;
                }
            }

            private void ObjectPath(Transform t)
            {
                if (t == game.decManager.transform) { data.Write("@manager"); return; }
                data.Write(t.name);
                data.Write(t.parent != null);
                if (t.parent == null) return;
                data.Write(t.GetSiblingIndex());
                ObjectPath(t.parent);
            }

            private void Value(object value, int depth = 0)
            {
                data.Write(value != null);
                if (value == null) return;
                data.Write(value.GetType().FullName);
                switch (value)
                {
                    case string s: data.Write(s); return;
                    case bool b: data.Write(b); return;
                    case float f: data.Write(f); return;
                    case double d: data.Write(d); return;
                    case Enum e: data.Write(e.ToString("D")); return;
                    case Object obj: UnityObject(obj); return;
                    case LevelEvent ev: data.Write(sourceIndices.TryGetValue(ev, out int index) ? index : -1); return;
                    case DateTime time: data.Write(time.Ticks); return;
                    case HashSet<string> set: Sequence(set.OrderBy(s => s, StringComparer.Ordinal), depth); return;
                    case IDictionary map:
                        Sequence(map.Keys.Cast<object>().OrderBy(x => Convert.ToString(x, CultureInfo.InvariantCulture), StringComparer.Ordinal), depth, map); return;
                    case IEnumerable seq: Sequence(seq, depth); return;
                }
                if (value.GetType().IsPrimitive || value is decimal)
                    data.Write(Convert.ToString(value, CultureInfo.InvariantCulture));
                else if (depth < 6 && (value.GetType().IsValueType || value.GetType().Assembly == typeof(scrDecoration).Assembly))
                    Fields(value, depth);
            }

            private void Sequence(IEnumerable sequence, int depth, IDictionary values = null)
            {
                if (depth >= 6) return;
                foreach (var entry in sequence)
                {
                    data.Write(true);
                    Value(entry, depth + 1);
                    if (values != null) Value(values[entry], depth + 1);
                }
                data.Write(false);
            }

            private void Fields(object obj, int depth)
            {
                var type = obj.GetType();
                if (!fields.TryGetValue(type, out var list))
                {
                    var found = new List<FieldInfo>();
                    for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(object); t = t.BaseType)
                        found.AddRange(t.GetFields(Instance | BindingFlags.DeclaredOnly).OrderBy(f => f.Name, StringComparer.Ordinal));
                    list = found.ToArray();
                    fields.Add(type, list);
                }
                foreach (var field in list)
                {
                    data.Write(field.Name);
                    Value(field.GetValue(obj), depth + 1);
                }
            }
        }
    }
}
#endif
