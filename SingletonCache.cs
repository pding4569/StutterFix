using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace StutterFix
{
    // 씬에 없는 싱글톤(scrController 등)의 반복 FindAnyObjectByType 풀스캔 막기.
    //
    // scrLevelMaker.instance 는 sceneInstanceID != handle 가드가 있어 씬당 한 번만 찾지만,
    // scrController / scrCamera / scrUIController / scrPlayerManager / scrVfx / scrVfxPlus / scrDecorationManager 의
    // instance getter 는 _instance == null 일 때마다 가드 없이 UnityEngine.Object.FindAnyObjectByType<T>() 를 부른다.
    // scnCalibration 처럼 scrController 가 없는 씬에서는 바닐라(scrConductor/AsyncInputManager)와 모드들(Overlayer/Quartz/StutterFix)이
    // 매 프레임 35회 호출해 MonoBehaviour 전체를 반복 스캔하면서 16.5ms/프레임(44fps)을 소모한다(2026-12-04 실측).
    // 씬이 바뀌거나(sceneLoaded/sceneUnloaded/activeSceneChanged/activeScene.handle 변화) 해당 컴포넌트가 깨어나기(Awake/Start) 전까지
    // 같은 씬의 null 결과를 기억해 재검색을 건너뛴다.
    internal static class SingletonCache
    {
        internal struct NullSceneGate
        {
            private int nullGen;
            private int nullHandle;

            internal bool IsNullCached(int gen, int handle)
            {
                return nullGen != 0 && nullGen == gen && nullHandle == handle;
            }

            internal void CacheNull(int gen, int handle)
            {
                nullGen = gen;
                nullHandle = handle;
            }

            internal void Clear()
            {
                nullGen = 0;
                nullHandle = 0;
            }
        }

        internal static long Skipped;
        private static int sceneGen = 1;
        private static bool subscribed;
        private static readonly List<Action> resets = new List<Action>();

        internal static void Install(Harmony h)
        {
            if (h == null) return;
            resets.Clear();
            Skipped = 0;
            sceneGen = 1;

            if (!subscribed)
            {
                SceneManager.sceneLoaded += OnSceneLoaded;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
                SceneManager.activeSceneChanged += OnActiveSceneChanged;
                subscribed = true;
            }

            int n = 0;
            if (Slot<scrController>.Install(h, "Awake")) n++;
            if (Slot<scrCamera>.Install(h, "Awake")) n++;
            if (Slot<scrUIController>.Install(h, "Awake")) n++;
            if (Slot<scrVfxPlus>.Install(h, "Awake")) n++;
            if (Slot<scrDecorationManager>.Install(h, "Awake")) n++;
            if (Slot<scrVfx>.Install(h, "Start")) n++;
            if (Slot<scrPlayerManager>.Install(h, null)) n++;

            Lg.I("[싱글톤 캐시] 설치 " + n + "개");
        }

        internal static void Shutdown()
        {
            if (subscribed)
            {
                SceneManager.sceneLoaded -= OnSceneLoaded;
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
                SceneManager.activeSceneChanged -= OnActiveSceneChanged;
                subscribed = false;
            }
            for (int i = 0; i < resets.Count; i++) resets[i]();
            resets.Clear();
            sceneGen = 1;
        }

        private static void BumpSceneGen()
        {
            unchecked { sceneGen++; }
            if (sceneGen == 0) sceneGen = 1;
        }

        private static void OnSceneLoaded(Scene s, LoadSceneMode m) { BumpSceneGen(); }
        private static void OnSceneUnloaded(Scene s) { BumpSceneGen(); }
        private static void OnActiveSceneChanged(Scene prev, Scene next) { BumpSceneGen(); }

        private static class Slot<T> where T : UnityEngine.Object
        {
            private static AccessTools.FieldRef<T> instRef;
            private static NullSceneGate gate;

            internal static bool Install(Harmony h, string wakeMethod)
            {
                var getter = AccessTools.PropertyGetter(typeof(T), "instance");
                var field = AccessTools.Field(typeof(T), "_instance");
                if (getter == null || field == null || !field.IsStatic || field.FieldType != typeof(T))
                    return false;

                instRef = AccessTools.StaticFieldRefAccess<T>(field);
                gate.Clear();
                resets.Add(Reset);

                h.Patch(getter, prefix: new HarmonyMethod(typeof(Slot<T>), nameof(GetPrefix)));
                if (wakeMethod != null)
                {
                    var wake = AccessTools.Method(typeof(T), wakeMethod, Type.EmptyTypes);
                    if (wake != null)
                        h.Patch(wake, prefix: new HarmonyMethod(typeof(Slot<T>), nameof(ClearNull)));
                }
                return true;
            }

            private static void Reset()
            {
                gate.Clear();
                instRef = null;
            }

            public static void ClearNull()
            {
                gate.Clear();
            }

            public static bool GetPrefix(ref T __result)
            {
                if (instRef == null) return true;
                ref T cur = ref instRef();
                if (cur != null)
                {
                    __result = cur;
                    return false;
                }
                int gen = sceneGen;
                int handle = SceneManager.GetActiveScene().handle;
                if (gate.IsNullCached(gen, handle))
                {
                    Skipped++;
                    __result = null;
                    return false;
                }
                cur = UnityEngine.Object.FindAnyObjectByType<T>();
                if (cur == null) gate.CacheNull(gen, handle);
                else gate.Clear();
                __result = cur;
                return false;
            }
        }
    }
}
