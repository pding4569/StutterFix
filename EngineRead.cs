using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 엔진 객체 상태를 관리→네이티브 호출 없이 바로 읽는다(2026-12-10).
    // 유니티의 getter(icall)가 읽는 메모리 자리를 그 getter 의 기계어에서 알아냈다. 실행 중에 그 getter 들의 바이트가
    // 아래 값과 정확히 같을 때만 쓴다(같은 코드 = 같은 자리). 하나라도 다르면 Ok=false 이고 부르는 쪽은 원래 API 를 쓴다.
    //   Transform.hasChanged   : h=[T+0x28], i=[T+0x30]; [h] 가 0 이 아니면(변환 작업 진행 중) 엔진이 기다리므로 원래 API 로; 아니면 ([h+0x48])[i] & (1<<전역)
    //   Renderer.enabled       : 가상 [vt+0xC8] = Renderer::GetEnabled -> [R+0x1BC] (가상 표 자리도 렌더러마다 확인)
    //   Renderer.forceRenderingOff : [R+0x138]
    //   Renderer.sortingOrder  : (short)[R+0x1B4]
    //   Renderer.sortingLayerID: (short)[R+0x1B6] 이 층 표의 순번(같은 순번 = 같은 ID)
    //   GameObject.activeInHierarchy : 캐시 [GO+0x47] (0xFF 면 아직 계산 안 됨 -> 원래 API)
    // 파괴된 객체는 관리 쪽 m_CachedPtr 가 0 이 되므로 그것을 먼저 본다(유니티의 == null 과 같은 판단).
    // 메인 스레드에서만 부른다.
    internal static unsafe class EngineRead
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);

        static bool tried, ok; static long mod; static long rendererGetEnabled;
        static AccessTools.FieldRef<UnityEngine.Object, IntPtr> cached;
        internal static string Why = "";
        internal static long Fallbacks;

        static readonly byte[] HasChangedGet = { 0x48,0x89,0x5C,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x57,0x48,0x83,0xEC,0x30,0x48,0x8B,0xF1,0xBF,0x01,0x00,0x00,0x00,0x8B,0x0D,0x8B,0x1F,0x0A,0x02,0x48,0xD3,0xE7,0x48,0x8B,0x5E,0x28,0x48,0x83,0x3B,0x00,0x74,0x2B,0x0F,0x10,0x03,0x48,0x8B,0x0D,0x64,0x4B,0x1A,0x02,0x41,0xB8,0x01,0x00,0x00,0x00,0x0F,0x29,0x44,0x24,0x20,0x48,0x8B,0x54,0x24,0x20,0x48,0x8B,0x49,0x20,0xE8,0x13,0x24,0x4A,0x00,0x33,0xC0,0x48,0x89,0x03,0x89,0x43,0x08,0x48,0x8B,0x46,0x28,0x8B,0x56,0x30,0x48,0x8B,0x5C,0x24,0x40,0x48,0x8B,0x74,0x24,0x48,0x48,0x8B,0x48,0x48,0x48,0x85,0x3C,0xD1,0x0F,0x95,0xC0,0x48,0x83,0xC4,0x30,0x5F,0xC3 };
        static readonly byte[] RendEnabledIcall = { 0x48,0x8B,0x01,0x48,0xFF,0xA0,0xC8,0x00,0x00,0x00 };
        static readonly byte[] RendererGetEnabled = { 0x0F,0xB6,0x81,0xBC,0x01,0x00,0x00,0xC3 };
        static readonly byte[] ForceOffGet = { 0x0F,0xB6,0x81,0x38,0x01,0x00,0x00,0xC3 };
        static readonly byte[] SortOrderGet = { 0x0F,0xBF,0x81,0xB4,0x01,0x00,0x00,0xC3 };
        static readonly byte[] SortLayerGet = { 0x48,0x8B,0x15,0x89,0x3A,0x17,0x02,0x0F,0xBF,0x81,0xB6,0x01,0x00,0x00 };
        static readonly byte[] GoActiveIcall = { 0xE9,0x3B,0xF8,0x23,0x00 };
        static readonly byte[] GoIsActive = { 0x40,0x53,0x48,0x83,0xEC,0x20,0x80,0x79,0x47,0xFF,0x48,0x8B,0xD9,0x74,0x0D,0x80,0x79,0x47,0x00,0x0F,0x95,0xC0 };
        const int SysIndexRva = 0x21703C8;   // hasChanged getter 의 mov ecx,[rip+0x20A1F8B] (다음 명령 0xCE43D)

        internal static bool Ok { get { if (!tried) Init(); return ok; } }

        // Transform.localPosition: Transform::GetLocalPosition 은 처음 읽을 때 [T+0x38] 핸들을 채우는 부수 효과가 있어 그때(0)는 원래 API 로.
        // 아니면 h=[T+0x28](진행 중 작업 [h]≠0 이면 원래 API), TRS 배열 [h+0x18] 의 i*48 자리 첫 12바이트.
        static readonly byte[] LocalPosIcall = { 0x40,0x53,0x48,0x83,0xEC,0x30,0x48,0x8B,0xDA,0x48,0x8D,0x54,0x24,0x20,0xE8,0xFD,0x59,0x5A,0x00,0xF2,0x0F,0x10,0x00,0xF2,0x0F,0x11,0x03,0x8B,0x40,0x08,0x89,0x43,0x08,0x48,0x83,0xC4,0x30,0x5B,0xC3 };
        static readonly byte[] GetLocalPosition = { 0x48,0x89,0x5C,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x57,0x48,0x83,0xEC,0x30,0x48,0x83,0x79,0x38,0x00,0x48,0x8B,0xF2,0x48,0x8B,0xD9,0x75,0x19,0x8B,0x41,0x08,0x89,0x44,0x24,0x28,0x48,0x8D,0x41,0x28,0x48,0x89,0x44,0x24,0x20,0x0F,0x10,0x44,0x24,0x20,0x0F,0x11,0x41,0x38,0x48,0x8B,0x79,0x28,0x48,0x83,0x3F,0x00,0x74,0x2B,0x0F,0x10,0x07,0x48,0x8B,0x0D,0xDF,0x02,0xC0,0x01,0x41,0xB8,0x01,0x00,0x00,0x00,0x0F,0x29,0x44,0x24,0x20,0x48,0x8B,0x54,0x24,0x20,0x48,0x8B,0x49,0x20,0xE8,0x8E,0xDB,0xEF,0xFF,0x33,0xC0,0x48,0x89,0x07,0x89,0x47,0x08,0x8B,0x43,0x30,0x48,0x8D,0x14,0x40,0x48,0x8B,0x43,0x28,0x48,0x8B,0x5C,0x24,0x40,0x48,0x03,0xD2,0x48,0x8B,0x48,0x18,0x48,0x8B,0xC6,0x0F,0x10,0x14,0xD1,0x0F,0x28,0xC2,0x66,0x0F,0x70,0xCA,0x55,0x0F,0x12,0xC2,0xF3,0x0F,0x11,0x46,0x08,0xF3,0x0F,0x11,0x16,0xF3,0x0F,0x11,0x4E,0x04,0x48,0x8B,0x74,0x24,0x48,0x48,0x83,0xC4,0x30,0x5F,0xC3 };
        static bool localTried, localOk;
        internal static bool LocalOk { get { if (!localTried) { localTried = true; try { localOk = Ok && Match(0xCD280, LocalPosIcall) && Match(0x672C90, GetLocalPosition); } catch { localOk = false; } } return localOk; } }
        internal static long LocalHits, LocalFallbacks;
        internal static bool TryLocalPosition(UnityEngine.Transform t, out Vector3 v)
        {
            long p = cached(t).ToInt64();
            if (p == 0 || *(long*)(p + 0x38) == 0) { v = default(Vector3); LocalFallbacks++; return false; }
            long h = *(long*)(p + 0x28); if (h == 0 || *(long*)h != 0) { v = default(Vector3); LocalFallbacks++; return false; }
            uint idx = *(uint*)(p + 0x30); float* f = (float*)(*(long*)(h + 0x18) + (long)idx * 48);
            v.x = f[0]; v.y = f[1]; v.z = f[2]; LocalHits++; return true;
        }

        // 로컬 변환 전체: 자리 3 + 빈칸, 회전 4, 크기 3 + 빈칸 (float 12개). 엔진 작업이 도는 중이거나 아직 핸들이 없으면 null
        internal static float* Trs(UnityEngine.Transform t)
        {
            if (!LocalOk) return null; long p = cached(t).ToInt64(); if (p == 0 || *(long*)(p + 0x38) == 0) return null;
            long h = *(long*)(p + 0x28); if (h == 0 || *(long*)h != 0) return null; return (float*)(*(long*)(h + 0x18) + (long)*(uint*)(p + 0x30) * 48);
        }

        internal static long Module { get { return Ok ? mod : 0; } }
        internal static bool MatchAt(int rva, byte[] b) { return Match(rva, b); }
        static bool Match(int rva, byte[] b) { byte* p = (byte*)(mod + rva); for (int i = 0; i < b.Length; i++) if (p[i] != b[i]) return false; return true; }
        static void Init()
        {
            tried = true;
            try
            {
                if (IntPtr.Size != 8) { Why = "32bit"; return; }
                mod = GetModuleHandleW("UnityPlayer.dll").ToInt64(); if (mod == 0) { Why = "no module"; return; }
                if (!Match(0xCE420, HasChangedGet)) { Why = "hasChanged bytes"; return; }
                if (!Match(0x8F3D0, RendEnabledIcall) || !Match(0x47DDE0, RendererGetEnabled)) { Why = "enabled bytes"; return; }
                if (!Match(0x8F4C0, ForceOffGet)) { Why = "forceOff bytes"; return; }
                if (!Match(0x90010, SortOrderGet) || !Match(0x8FFC0, SortLayerGet)) { Why = "sorting bytes"; return; }
                if (!Match(0xBE690, GoActiveIcall) || !Match(0x2FDED0, GoIsActive)) { Why = "active bytes"; return; }
                var f = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr");
                if (f == null || f.FieldType != typeof(IntPtr)) { Why = "m_CachedPtr"; return; }
                cached = AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>(f);
                int si = *(int*)(mod + SysIndexRva); if (si < 0 || si > 63) { Why = "system index " + si; return; }
                rendererGetEnabled = mod + 0x47DDE0;
                ok = true; Why = "ok";
            }
            catch (Exception e) { Why = e.GetType().Name; ok = false; }
        }

        internal static long Ptr(UnityEngine.Object o) { return (object)o == null ? 0 : cached(o).ToInt64(); }
        // Behaviour.enabled: 가상 [vt+0xC8] = Behaviour::GetEnabled(0x2DA830) -> [B+0x28] != 0. 관리 래퍼와 icall 을 거치지 않고 읽는다
        static bool behaviourTried, behaviourOk; static readonly byte[] BehaviourGetEnabled = { 0x80,0x79,0x28,0x00,0x0F,0x95,0xC0,0xC3 };
        internal static bool BehaviourOk(UnityEngine.Behaviour o)
        {
            if (!behaviourTried) { behaviourTried = true; behaviourOk = Ok && Match(0x2DA830, BehaviourGetEnabled); }
            if (!behaviourOk) return false; long p = Ptr(o); if (p == 0) return false; long vt = *(long*)p; return *(long*)(vt + 0xC8) == mod + 0x2DA830 && *(byte*)(p + 0x28) != 0 == o.enabled;
        }
        // GameObject 의 컴포넌트 목록: [GO+0x20] = 16바이트 칸(뒤 8바이트가 컴포넌트), [GO+0x30] = 개수. GetComponentCount 와 GetComponentIndex 의 기계어로 확인
        static bool listTried, listOk; static readonly byte[] ComponentCount = { 0x8B,0x41,0x30,0xC3 }, ComponentIndex = { 0x48,0x63,0x41,0x30,0x45,0x33,0xC9,0x85,0xC0,0x7E,0x29,0x4C,0x8B,0xD0,0x45,0x8B,0xC1,0x48,0x8B,0x41,0x20,0x48,0x83,0xC0,0x08 };
        internal static bool ListOk { get { if (!listTried) { listTried = true; listOk = Ok && Match(0x75D10, ComponentCount) && Match(0xBE560, ComponentIndex); } return listOk; } }
        internal static long Component(long go, int i) { return *(long*)(*(long*)(go + 0x20) + 16L * i + 8); }
        internal static bool BehaviourEnabled(UnityEngine.Behaviour o) { long p = cached(o).ToInt64(); if (p == 0) throw new UnityEngine.MissingReferenceException(); return *(byte*)(p + 0x28) != 0; }
        // 렌더러의 가상 표 GetEnabled 자리가 Renderer::GetEnabled 인지(MeshRenderer 가 바꾸지 않았는지)
        internal static bool RendererOk(long r) { if (r == 0) return false; long vt = *(long*)r; return *(long*)(vt + 0xC8) == rendererGetEnabled; }
        // 1 = 바뀜, 0 = 안 바뀜, -1 = 원래 API 로(변환 작업 진행 중이거나 계층 없음)
        internal static int HasChanged(long t)
        {
            long h = *(long*)(t + 0x28); if (h == 0 || *(long*)h != 0) { Fallbacks++; return -1; }
            uint idx = *(uint*)(t + 0x30); ulong* sc = *(ulong**)(h + 0x48);
            int bit = *(int*)(mod + SysIndexRva);
            return (sc[idx] & (1UL << bit)) != 0 ? 1 : 0;
        }
        internal static bool RendererEnabled(long r) { return *(byte*)(r + 0x1BC) != 0; }
        internal static bool ForceOff(long r) { return *(byte*)(r + 0x138) != 0; }
        internal static int SortOrder(long r) { return *(short*)(r + 0x1B4); }
        internal static int SortLayerRaw(long r) { return *(short*)(r + 0x1B6); }
        // 1 = 켜짐, 0 = 꺼짐, -1 = 아직 계산 안 됨(원래 API 로)
        internal static int ActiveInHierarchy(long go) { byte b = *(byte*)(go + 0x47); if (b == 0xFF) { Fallbacks++; return -1; } return b != 0 ? 1 : 0; }
    }
}
