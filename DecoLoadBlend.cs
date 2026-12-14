using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BlendModes;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static class DecoLoadBlend
    {
        internal static bool Enabled;
        [ThreadStatic] private static bool active;
        [ThreadStatic] private static ShaderResources resources;
        [ThreadStatic] private static Dictionary<string, Shader> shaders;
        [ThreadStatic] private static List<Material> materials;
#if AUTOTEST
        internal static int ShaderHits, MaterialWrites;
#endif

        internal static void Install(Harmony harmony)
        {
            var method = AccessTools.Method(typeof(BlendModeEffect), "SetMaterialProperties", new[] { typeof(bool) });
            if (method != null)
                harmony.Patch(method, transpiler: new HarmonyMethod(typeof(DecoLoadBlend), nameof(Transpile)));
        }

        internal static void Begin()
        {
#if AUTOTEST
            ShaderHits = MaterialWrites = 0;
#endif
            active = Enabled;
        }

        internal static void Stop()
        {
            active = false;
            resources = null;
            shaders = null;
            materials = null;
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var changes = new (MethodInfo From, string To, int Count)[]
            {
                (AccessTools.Method(typeof(ShaderResources), nameof(ShaderResources.ShaderExists)), nameof(ShaderExists), 1),
                (AccessTools.Method(typeof(ShaderResources), nameof(ShaderResources.GetShaderByName)), nameof(FindShader), 2),
                (AccessTools.Method(typeof(ComponentExtension), nameof(ComponentExtension.SetRenderMaterial)), nameof(AssignMaterial), 1),
            };
            if (changes.Any(change => code.Count(i => i.Calls(change.From)) != change.Count))
            {
                Lg.I("[장식 블렌드 로딩] 호출 위치가 바뀌어 원래 경로 사용");
                return code;
            }
            foreach (var change in changes)
            {
                var replacement = AccessTools.Method(typeof(DecoLoadBlend), change.To);
                foreach (var instruction in code.Where(i => i.Calls(change.From)))
                {
                    instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                    instruction.operand = replacement;
                }
            }
            return code;
        }

        private static bool ShaderExists(ShaderResources source, string name) =>
            active ? FindShader(source, name) != null : source.ShaderExists(name);

        private static Shader FindShader(ShaderResources source, string name)
        {
            if (!active) return source.GetShaderByName(name);
            if (resources != source || shaders == null)
            {
                resources = source;
                shaders = new Dictionary<string, Shader>(StringComparer.Ordinal);
            }
            if (shaders.TryGetValue(name, out var shader) && shader)
            {
#if AUTOTEST
                ShaderHits++;
#endif
                return shader;
            }
            shader = source.GetShaderByName(name);
            if (shader) shaders[name] = shader;
            return shader;
        }

        private static void AssignMaterial(ComponentExtension extension, Material material)
        {
            if (active && extension.IsExtendedComponentValid)
            {
                var type = extension.GetType();
                if (type == typeof(SpriteRendererExtension) || type == typeof(MeshRendererVisualDecoExtension) || type == typeof(MeshRendererExtension))
                {
                    var renderer = extension.GetExtendedComponent<Renderer>();
                    var slots = materials ??= new List<Material>(4);
                    renderer.GetSharedMaterials(slots);
                    if (slots.Count != 0)
                    {
                        for (int i = 0; i < slots.Count; i++) slots[i] = material;
                        renderer.SetSharedMaterials(slots);
#if AUTOTEST
                        MaterialWrites++;
#endif
                        return;
                    }
                }
            }
            extension.SetRenderMaterial(material);
        }
    }
}
