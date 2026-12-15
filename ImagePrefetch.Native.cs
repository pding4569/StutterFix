using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    public static partial class ImagePrefetch
    {
        private static bool nativeFactoryPatched, nativeSpritePatched;
        private static NativeTexCreate.Batch nativeBatch;
        private static string nativeLast = "no_sample";
        [ThreadStatic] private static int nativeSpriteDepth;

        // Match only the contiguous constructor/store/load/LoadImage sequence;
        // retain the game's file check, status, name, shrink, Apply and wrap code.
        private static bool PatchNativeFactory(List<CodeInstruction> code, int loadImage)
        {
            int ctor = loadImage - 4;
            if (ctor < 0 || code[ctor].opcode != OpCodes.Newobj ||
                !Equals(code[ctor].operand, AccessTools.Constructor(typeof(Texture2D),
                    new[] { typeof(int), typeof(int), typeof(TextureFormat), typeof(bool) }))) return false;
            var store = code[ctor + 1];
            var loadTexture = code[ctor + 2];
            var loadData = code[ctor + 3];
            int slot = LocalSlot(store, true);
            int dataSlot = LocalSlot(loadData, false);
            if (slot < 0 || dataSlot < 0 || slot == dataSlot || slot != LocalSlot(loadTexture, false)) return false;
            // Harmony's Label field is compiled against the game's mscorlib.
            var labels = AccessTools.Field(typeof(CodeInstruction), "labels");
            if (labels == null) return false;
            for (int i = ctor; i <= loadImage; i++)
                if (!(labels.GetValue(code[i]) is System.Collections.IList list) || list.Count != 0 || code[i].blocks.Count != 0) return false;

            var data = new CodeInstruction(loadData.opcode, loadData.operand);
            var address = CodeInstruction.LoadLocal(slot, useAddress: true);
            var factory = AccessTools.Method(typeof(ImagePrefetch), nameof(LoadImageWithTexture));
            if (factory == null) return false;
            code[ctor] = data;
            code[ctor + 1] = address;
            code[ctor + 2] = new CodeInstruction(OpCodes.Nop);
            code[ctor + 3] = new CodeInstruction(OpCodes.Nop);
            code[loadImage].operand = factory;
            return true;
        }

        private static int LocalSlot(CodeInstruction instruction, bool store)
        {
            var op = instruction.opcode;
            if (op == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0)) return 0;
            if (op == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1)) return 1;
            if (op == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2)) return 2;
            if (op == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3)) return 3;
            if (op != (store ? OpCodes.Stloc : OpCodes.Ldloc) && op != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)) return -1;
            switch (instruction.operand)
            {
                case System.Reflection.LocalVariableInfo local: return local.LocalIndex;
                case byte index: return index;
                case ushort index: return index;
                case int index: return index;
                default: return -1;
            }
        }

        private static IEnumerable<CodeInstruction> NativeSpriteTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
#if AUTOTEST
            var spriteCtor = AccessTools.Constructor(typeof(TextureManager.CustomSprite), new[] {
                typeof(Texture2D), typeof(DateTime), typeof(bool), typeof(bool), typeof(float), typeof(SpriteMeshType) });
            foreach (var instruction in code)
                if (instruction.opcode == OpCodes.Newobj && Equals(instruction.operand, spriteCtor))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(ImagePrefetch), nameof(TimedSpriteCtor));
                }
#endif
            var load = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.LoadTexture));
            int call = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(load)) continue;
                if (call >= 0) { nativeSpritePatched = false; return code; }
                call = i;
            }
            nativeSpritePatched = call >= 0;
            if (nativeSpritePatched)
                code[call].operand = AccessTools.Method(typeof(ImagePrefetch), nameof(LoadNativeSpriteTexture));
            return code;
        }

#if AUTOTEST
        private static void PatchNativeTiming(List<CodeInstruction> code)
        {
            var name = AccessTools.PropertySetter(typeof(UnityEngine.Object), nameof(UnityEngine.Object.name));
            var filename = AccessTools.Method(typeof(System.IO.Path), nameof(System.IO.Path.GetFileName), new[] { typeof(string) });
            var wrap = AccessTools.PropertySetter(typeof(Texture), nameof(Texture.wrapMode));
            var apply = AccessTools.Method(typeof(Texture2D), nameof(Texture2D.Apply), new[] { typeof(bool), typeof(bool) });
            foreach (var instruction in code)
            {
                string hook = instruction.Calls(name) ? nameof(TimedTextureName)
                    : instruction.Calls(filename) ? nameof(TimedFilename)
                    : instruction.Calls(wrap) ? nameof(TimedWrapMode)
                    : instruction.Calls(apply) ? nameof(TimedTextureApply) : null;
                if (hook == null) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(ImagePrefetch), hook);
            }
        }

        private static string TimedFilename(string path)
        {
            long t = NativeTexAudit.StartStage();
            string filename = System.IO.Path.GetFileName(path);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.Filename, t);
            return filename;
        }

        private static void TimedTextureName(UnityEngine.Object texture, string name)
        {
            long t = NativeTexAudit.StartStage();
            texture.name = name;
            NativeTexAudit.EndStage(NativeTexAudit.Stage.Name, t);
        }

        private static void TimedWrapMode(Texture texture, TextureWrapMode mode)
        {
            long t = NativeTexAudit.StartStage();
            texture.wrapMode = mode;
            NativeTexAudit.EndStage(NativeTexAudit.Stage.WrapMode, t);
        }

        private static void TimedTextureApply(Texture2D texture, bool updateMipmaps, bool makeNoLongerReadable)
        {
            long t = NativeTexAudit.StartStage();
            texture.Apply(updateMipmaps, makeNoLongerReadable);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.Apply, t);
        }

        private static TextureManager.CustomSprite TimedSpriteCtor(Texture2D texture, DateTime modified,
            bool internalLevel, bool bundle, float ppu, SpriteMeshType mesh)
        {
            long t = NativeTexAudit.StartStage();
            var sprite = new TextureManager.CustomSprite(texture, modified, internalLevel, bundle, ppu, mesh);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.SpriteCtor, t);
            return sprite;
        }
#endif

        private static Texture2D LoadNativeSpriteTexture(string path, out ADOFAI.LoadResult status, int maxSide)
        {
            if (nativeBatch == null) return TextureManager.LoadTexture(path, out status, maxSide);
            nativeSpriteDepth++;
            try { return TextureManager.LoadTexture(path, out status, maxSide); }
            finally { nativeSpriteDepth--; }
        }

        private static NativeTexCreate.Batch BeginNativeTextures()
        {
            if (Main.Config?.NativeTexCreate != true) { nativeLast = "disabled"; return null; }
            string reason;
            if (!nativeFactoryPatched || !nativeSpritePatched) reason = "game_il_unsupported";
            else if (ADOBase.isLevelEditor || ADOBase.isInternalLevel || ADOBase.isBundleLevel || GCS.internalLevelName != null) reason = "scene_excluded";
            else if (Resilience.SafeMode || (TexCompress.Planned && !NativeDirectDxt)) reason = "compression_or_safe_mode";
            else
            {
                var batch = NativeTexCreate.Open(out reason, (long)SystemInfo.graphicsMemorySize << 20,
                    (long)Math.Max(0, MaxPendingMB) << 20);
                if (batch != null) { nativeLast = "ready"; return batch; }
            }
            nativeLast = reason;
            Lg.I("NATIVETEX_OPEN reason=" + reason);
            return null;
        }

        private static bool LoadImageWithTexture(int width, int height, TextureFormat format, bool mipChain,
            byte[] data, out Texture2D texture)
        {
            if (nativeSpriteDepth > 0 && running && loadMaxSide == -1 && data != null &&
                markers != null && markers.TryGetValue(data, out var item) && CanWrap(item))
            {
                long t0 = Stopwatch.GetTimestamp();
                texture = item.Native.Wrap();
                if (texture)
                {
                    bool blocks = item.Native.Format != TextureFormat.RGBA32;
                    try
                    {
                        RegisterTextureMetadata(texture, item);
                        if (!blocks && item.Offload != null)
                        {
#if AUTOTEST
                            item.Offload.ExternalTexture = true;
#endif
                            ImageOffload.RecordUpload(texture, item.Offload);
                        }
                        if (blocks && !item.Bc7) TexCompress.MarkAlreadyCompressed(texture);
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Object.Destroy(texture);
                        texture = null;
                        Lg.I("NATIVETEX adopt_error=" + ex.GetType().Name);
                    }
                    if (texture)
                    {
                        markers.Remove(data);
                        try
                        {
                            if (item.Bc7) Bc7Used++;
                            used++;
                            putMs += NativeTexCreate.Ms(Stopwatch.GetTimestamp() - t0);
#if AUTOTEST
                            var payload = blocks ? item.Blocks : item.Pixels;
                            long bytes = blocks ? item.BlockSize : item.Size;
                            CaptureAuditPayload(payload, checked((int)bytes));
                            NativeTexAudit.CompareImage(item.Path, payload, bytes, texture);
#endif
                            return true;
                        }
                        finally { ReleaseTakenImage(item); }
                    }
                }
            }
#if AUTOTEST
            long ctorStart = NativeTexAudit.StartStage();
#endif
            texture = new Texture2D(width, height, format, mipChain);
#if AUTOTEST
            NativeTexAudit.EndStage(NativeTexAudit.Stage.LegacyCtor, ctorStart);
#endif
            return LoadImage(texture, data);
        }

        private static bool NativeDirectDxt => TexCompress.OwnOption && !Compat.Pacl2 && !Compat.Pacl2Lossy;

        private static bool CanWrap(Item item)
        {
            if (item.Native == null || (Edition.Dev && (item.Extra || item.Jpg))) return false;
            if (item.Native.Format == TextureFormat.RGBA32)
                return !TexCompress.Planned;
            if (item.Bc7) return !TexCompress.Planned && item.BlocksReady;
            // Only the low-end option's already-final DXT upload qualifies.
            // PACL2 owns its Compress/Apply sequence even when it uses cached blocks.
            return NativeDirectDxt && item.BlocksReady && (item.CachedBlocks || TexCompress.DirectAllowed);
        }

        private static void ReleasePrepared(Item item)
        {
            item.Native?.Dispose();
            item.Native = null;
        }

        // gate held. Keep the CPU payload owned by the item while the worker
        // creates the GPU resource, even if the main thread already took it.
        private static void PinNativeInput(Item item)
        {
            item.NativePending = true;
            item.InFlight++;
        }

        private static void PrepareNative(Item item, NativeTexCreate.Batch batch, TextureFormat format, IntPtr data, long bytes)
        {
            NativeTexCreate.Prepared prepared = null;
            try
            {
                lock (gate)
                    if (!running || item.State != 2 || item.Abandoned || item.Requested) return;

                prepared = batch.Create(format, item.Width, item.Height, data, bytes);
            }
            finally
            {
                lock (gate)
                {
                    item.NativePending = false;
                    item.InFlight--;
                    if (running && item.State == 2 && !item.Abandoned)
                    {
                        item.Native = prepared;
                        prepared = null;
                    }
                    ReleaseIfDone(item);
                }
                prepared?.Dispose();
            }
        }

        internal static string NativeTexStatus =>
            $"enabled={Main.Config?.NativeTexCreate == true} mode=ShellUpdate exports={SfNative.NativeTexReady} factory={nativeFactoryPatched} sprite={nativeSpritePatched} last=[{nativeLast}] {NativeTexLeaseRunner.Status}";
    }
}
