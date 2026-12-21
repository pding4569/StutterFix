using System;
using System.Collections.Generic;
using UnityEngine;

namespace StutterFix
{
    internal static partial class ExitFix
    {
        private static readonly Dictionary<Type, bool> cfpType = new Dictionary<Type, bool>();
        private static readonly List<MonoBehaviour> cfpTmp = new List<MonoBehaviour>(16);
        private struct CfpSlot { public Type Type; public bool Filter; }
        private static readonly List<CfpSlot> cfpLayout = new List<CfpSlot>(16);

        // Setup 끝의 GetComponents<MonoBehaviour>().Where(...).ToArray() 와 같은 순서·객체.
        // 개수만으로 구성이 같다고 판단하지 않는다: 같은 개수로 컴포넌트가 교체돼도 매번 다시 읽는다.
        // GameObject 의 배열/목록 오버로드는 같은 GetComponentsInternal 인수로 조회하며, 목록 쪽만 새 배열을 만들지 않는다.
        private static MonoBehaviour[] CfpCache(scrDecoration d)
        {
            cfpTmp.Clear();
            try
            {
                d.gameObject.GetComponents(cfpTmp);
                var previous = d.cfpCache;
                bool same = previous != null;
                int count = 0;
                for (int i = 0; i < cfpTmp.Count; i++)
                {
                    var c = cfpTmp[i];
                    var t = c.GetType();   // 원래처럼 missing script(null)는 실패해 전체 Setup 으로 돌아간다
                    bool yes;
                    if (i < cfpLayout.Count && ReferenceEquals(cfpLayout[i].Type, t)) yes = cfpLayout[i].Filter;
                    else
                    {
                        if (!cfpType.TryGetValue(t, out yes)) { yes = t.Name.StartsWith("CameraFilterPack_"); cfpType[t] = yes; }
                        var slot = new CfpSlot { Type = t, Filter = yes };
                        if (i < cfpLayout.Count) cfpLayout[i] = slot;
                        else cfpLayout.Add(slot);
                    }
                    if (!yes) continue;
                    if (same && (count >= previous.Length || !ReferenceEquals(previous[count], c))) same = false;
                    cfpTmp[count++] = c;   // 아직 읽지 않은 칸은 덮지 않는다
                }
                // 게임 IL: Setup 은 cfpCache 필드만 교체하고 UpdateShader 는 ldelem.ref 로 읽는다.
                // 배열 자체를 수정하거나 배열의 새 객체 여부로 분기하지 않으므로, 결과가 같으면 재사용해도 된다.
                if (same && count == previous.Length) return previous;
                if (count == 0) return Array.Empty<MonoBehaviour>();
                var result = new MonoBehaviour[count];
                cfpTmp.CopyTo(0, result, 0, count);
                return result;
            }
            finally { cfpTmp.Clear(); }   // 마지막 장식(또는 실패한 장식)의 컴포넌트를 붙잡지 않는다
        }
    }
}
