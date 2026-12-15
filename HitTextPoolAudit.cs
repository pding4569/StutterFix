using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace StutterFix
{
    internal static class HitTextPoolAudit
    {
        private const int TraceLimit = 16384;
        private static readonly Regex ObjectId = new Regex("\"(?:instanceID|m_InstanceID)\"\\s*:\\s*(-?\\d+)");
        private static string last = "path=none";
        private static Dictionary<scrHitTextMesh, int> recording;
        private static Scene traceScene;
        private static readonly int[] trace = new int[TraceLimit];
        private static int traceCount;
        private static int[] baseline;

        internal static void Install(Harmony harmony)
        {
            var show = AccessTools.Method(typeof(scrHitTextMesh), nameof(scrHitTextMesh.Show));
            harmony.Patch(show, postfix: new HarmonyMethod(typeof(HitTextPoolAudit), nameof(Shown)) { priority = Priority.Last });
            SceneManager.sceneUnloaded += StopTraceInScene;
        }

        internal static void Unload()
        {
            SceneManager.sceneUnloaded -= StopTraceInScene;
            recording = null;
            baseline = null;
            traceCount = 0;
            last = "path=none";
        }

        private static void StopTraceInScene(Scene scene)
        {
            if (scene == traceScene) recording = null;
        }

        internal static void Constructed(string path, int instances, double ms)
        {
            last = FormattableString.Invariant($"path={path} instantiate={instances} ms={ms:F3}");
            Lg.I("[hitpool] " + last);
        }

        private static void Shown(scrHitTextMesh __instance, bool __runOriginal)
        {
            if (recording == null || !__runOriginal || __instance.dead || !recording.TryGetValue(__instance, out int slot)) return;
            if (traceCount < TraceLimit) trace[traceCount] = slot;
            if (traceCount <= TraceLimit) traceCount++;
        }

        internal static string Command(string arg)
        {
            if (arg == "" || arg == "status") return "[hitpool] " + last;
            var players = scrPlayerManager.instance;
            var manager = players ? players.hitTextManager : null;
            switch (arg)
            {
                case "audit": return CompareFresh(manager);
                case "trace begin":
                    if (manager == null) return "[hitpool] NO_POOL";
                    recording = new Dictionary<scrHitTextMesh, int>();
                    foreach (var entry in HitTextPool.Rows(manager))
                        for (int i = 0; i < entry.Value.Length; i++)
                            recording.Add(entry.Value[i], (int)entry.Key * 100 + i);
                    traceScene = scrController.instance.gameObject.scene;
                    traceCount = 0;
                    return "[hitpool] TRACE_BEGIN " + last;
                case "trace save":
                case "trace compare":
                    recording = null;
                    if (arg == "trace save") baseline = null;
                    if (traceCount == 0 || traceCount > TraceLimit) return "[hitpool] TRACE_INVALID count=" + traceCount;
                    if (arg == "trace save")
                    {
                        baseline = trace.Take(traceCount).ToArray();
                        return "[hitpool] TRACE_SAVED count=" + traceCount + " hash=" + TraceHash(baseline, baseline.Length);
                    }
                    if (baseline == null) return "[hitpool] TRACE_NO_BASELINE";
                    int common = Math.Min(baseline.Length, traceCount);
                    int first = 0;
                    while (first < common && baseline[first] == trace[first]) first++;
                    bool match = first == common && traceCount == baseline.Length;
                    return "[hitpool] " + (match ? "TRACE_MATCH" : "TRACE_DIFF first=" + first) +
                        " baseline=" + baseline.Length + " candidate=" + traceCount + " hash=" + TraceHash(trace, traceCount);
                default: return "[hitpool] status | audit | trace begin | trace save | trace compare";
            }
        }

        private static string TraceHash(int[] slots, int count)
        {
            var bytes = new byte[count * sizeof(int)];
            Buffer.BlockCopy(slots, 0, bytes, 0, bytes.Length);
            using var sha = SHA256.Create();
            return Hex(sha.ComputeHash(bytes));
        }

        private static string CompareFresh(scrHitTextManager manager)
        {
            if (manager == null || !manager.hitTextContainer) return "[hitpool] NO_POOL";
            if (recording != null || (ADOBase.conductor && ADOBase.conductor.hasSongStarted))
                return "[hitpool] AUDIT_REQUIRES_IDLE";

            // Explicit diagnostic. Use the actual constructor with the reuse and capture branch bypassed.
            HitTextPool.Fixture = true;
            scrHitTextManager fresh = null;
            try
            {
                fresh = new scrHitTextManager(manager.playerManager);
                // scnGame may hide the root before the first input. Match that outer
                // visibility state while comparing each slot's own active flags.
                fresh.hitTextContainer.SetActive(manager.hitTextContainer.activeSelf);
                using var sha = SHA256.Create();
                var expected = Snapshot(fresh, sha);
                var actual = Snapshot(manager, sha);
                var keys = expected.Keys.Union(actual.Keys).ToArray();
                var differences = keys.Where(key => !expected.TryGetValue(key, out var a) ||
                    !actual.TryGetValue(key, out var b) || a != b).ToArray();
                return "[hitpool] " + (differences.Length == 0 ? "AUDIT_MATCH" : "AUDIT_DIFF") +
                    " entries=" + keys.Length + " diff=" + differences.Length +
                    " vanilla=" + Digest(expected, sha) + " current=" + Digest(actual, sha) +
                    (differences.Length == 0 ? "" : " first=" + differences[0]) + " " + last;
            }
            finally
            {
                HitTextPool.Fixture = false;
                if (fresh != null && fresh.hitTextContainer)
                {
                    fresh.hitTextContainer.SetActive(false);
                    foreach (var row in HitTextPool.Rows(fresh).Values)
                        foreach (var mesh in row) HitTextFade.Forget(mesh);
                    Object.Destroy(fresh.hitTextContainer);
                }
            }
        }

        private static Dictionary<string, string> Snapshot(scrHitTextManager manager, SHA256 sha)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var root = manager.hitTextContainer.transform;
            result.Add("root", Hash(sha, data => WriteTransform(data, root)));
            result.Add("row-order", Hash(sha, data =>
            {
                foreach (var entry in HitTextPool.Rows(manager)) data.Write((int)entry.Key);
            }));
            foreach (var entry in HitTextPool.Rows(manager))
            {
                for (int index = 0; index < entry.Value.Length; index++)
                {
                    var mesh = entry.Value[index];
                    var clone = mesh.transform;
                    while (clone.parent && clone.parent != root) clone = clone.parent;
                    var refs = new Dictionary<int, string>();
                    Register(clone, "clone", refs);
                    result.Add(entry.Key + "/" + index, Hash(sha, data =>
                    {
                        data.Write(clone.GetSiblingIndex());
                        data.Write(mesh.dead);
                        data.Write(mesh.text.GetInstanceID() == mesh.GetComponent<TextMeshPro>().GetInstanceID());
                        WriteAsset(data, HitTextPool.MeshCamera(mesh));
                        data.Write(HitTextPool.MeshForceOnScreen(mesh));
                        data.Write(HitTextPool.MeshMinBorderDistance(mesh));
                        WriteNode(data, clone, refs);
                    }));
                }
            }
            return result;
        }

        private static string Digest(Dictionary<string, string> values, SHA256 sha) => Hash(sha, data =>
        {
            foreach (var entry in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                data.Write(entry.Key);
                data.Write(entry.Value);
            }
        });

        private static string Hash(SHA256 sha, Action<BinaryWriter> write)
        {
            using var bytes = new MemoryStream();
            using var data = new BinaryWriter(bytes);
            write(data);
            data.Flush();
            return Hex(sha.ComputeHash(bytes.GetBuffer(), 0, (int)bytes.Length));
        }

        private static string Hex(byte[] data) => BitConverter.ToString(data).Replace("-", "");

        private static void Register(Transform node, string path, Dictionary<int, string> refs)
        {
            refs[node.gameObject.GetInstanceID()] = path;
            var components = node.GetComponents<Component>();
            for (int i = 0; i < components.Length; i++)
            {
                var component = components[i];
                if (!component) continue;
                string key = path + "/" + i;
                refs[component.GetInstanceID()] = key;
                if (component is TextMeshPro tmp)
                {
                    // Match generated mesh and material references by slot. Write the actual
                    // asset IDs for fonts/textures and the material properties separately.
                    var filter = tmp.GetComponent<MeshFilter>();
                    if (filter && filter.sharedMesh) refs[filter.sharedMesh.GetInstanceID()] = key + "/mesh";
                    if (tmp.fontSharedMaterial) refs[tmp.fontSharedMaterial.GetInstanceID()] = key + "/material";
                }
            }
            for (int i = 0; i < node.childCount; i++) Register(node.GetChild(i), path + "/" + i, refs);
        }

        private static void WriteNode(BinaryWriter data, Transform node, Dictionary<int, string> refs)
        {
            WriteTransform(data, node);
            var components = node.GetComponents<Component>();
            data.Write(components.Length);
            foreach (var component in components)
            {
                data.Write(component ? component.GetType().FullName : "");
                if (component is Behaviour behaviour) data.Write(behaviour.enabled);
                if (component is MonoBehaviour script)
                {
                    string json = JsonUtility.ToJson(script);
                    if ((script is scrHitTextMesh || script is TextMeshPro) && (string.IsNullOrEmpty(json) || json == "{}"))
                        throw new InvalidOperationException("No serialized fields exported for " + script.GetType().Name);
                    data.Write(ObjectId.Replace(json, match =>
                        refs.TryGetValue(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), out var local)
                        ? "\"localRef\":\"" + local + "\"" : match.Value));
                }
                if (component is TextMeshPro tmp)
                {
                    WriteAsset(data, tmp.font);
                    WriteMaterial(data, tmp.fontSharedMaterial);
                    data.Write(tmp.text ?? "");
                    data.Write(tmp.fontSize);
                    Write(data, tmp.color);
                }
                if (component is Renderer renderer)
                {
                    data.Write(renderer.enabled);
                    data.Write(renderer.sortingLayerID);
                    data.Write(renderer.sortingOrder);
                    data.Write(renderer.renderingLayerMask);
                    data.Write(renderer.HasPropertyBlock());
                    var materials = renderer.sharedMaterials;
                    data.Write(materials.Length);
                    foreach (var material in materials) WriteMaterial(data, material);
                }
                if (component is ParticleSystem particles)
                {
                    data.Write(particles.isPlaying);
                    data.Write(particles.particleCount);
                    var size = particles.main.startSize;
                    data.Write(size.constantMin); data.Write(size.constantMax);
                    var velocity = particles.velocityOverLifetime;
                    data.Write(velocity.x.constantMin); data.Write(velocity.x.constantMax);
                    data.Write(velocity.y.constantMin); data.Write(velocity.y.constantMax);
                }
            }
            for (int i = 0; i < node.childCount; i++) WriteNode(data, node.GetChild(i), refs);
        }

        private static void WriteTransform(BinaryWriter data, Transform t)
        {
            var go = t.gameObject;
            data.Write(go.name);
            data.Write(go.tag);
            data.Write(go.layer);
            data.Write(go.activeSelf);
            data.Write(go.activeInHierarchy);
            data.Write(go.isStatic);
            data.Write(t.childCount);
            Write(data, t.localPosition);
            Write(data, t.localRotation);
            Write(data, t.localScale);
        }

        private static void WriteMaterial(BinaryWriter data, Material material)
        {
            var shader = material ? material.shader : null;
            WriteAsset(data, shader);
            if (!shader) return;
            data.Write(material.renderQueue);
            data.Write(material.enableInstancing);
            data.Write(material.doubleSidedGI);
            data.Write((int)material.globalIlluminationFlags);
            var keywords = material.shaderKeywords;
            Array.Sort(keywords, StringComparer.Ordinal);
            data.Write(keywords.Length);
            foreach (var keyword in keywords) data.Write(keyword);
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                int id = shader.GetPropertyNameId(i);
                switch (shader.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: Write(data, material.GetColor(id)); break;
                    case ShaderPropertyType.Vector: Write(data, material.GetVector(id)); break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range: data.Write(material.GetFloat(id)); break;
                    case ShaderPropertyType.Int: data.Write(material.GetInteger(id)); break;
                    case ShaderPropertyType.Texture:
                        WriteAsset(data, material.GetTexture(id));
                        var offset = material.GetTextureOffset(id);
                        var scale = material.GetTextureScale(id);
                        data.Write(offset.x); data.Write(offset.y); data.Write(scale.x); data.Write(scale.y);
                        break;
                }
            }
        }

        private static void WriteAsset(BinaryWriter data, Object asset) => data.Write(asset ? asset.GetInstanceID() : 0);
        private static void Write(BinaryWriter data, Vector3 v) { data.Write(v.x); data.Write(v.y); data.Write(v.z); }
        private static void Write(BinaryWriter data, Vector4 v) { data.Write(v.x); data.Write(v.y); data.Write(v.z); data.Write(v.w); }
        private static void Write(BinaryWriter data, Quaternion q) { data.Write(q.x); data.Write(q.y); data.Write(q.z); data.Write(q.w); }
    }
}
