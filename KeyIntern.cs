using System;
using System.Collections.Generic;
using ADOFAI;

namespace StutterFix
{
    // 이벤트 사전 키를 intern 된 문자열로.
    // LevelEvent 의 data/disabled 사전 키는 게임 시작 때 만든 GCS.levelEventsInfo[...].propertiesInfo 의 키를 그대로 쓴다(LevelEvent.Decode).
    // 그 키는 JSON 에서 새로 만든 문자열이라 게임 코드의 글자 상수("positionOffset" 등)와 다른 객체여서, 사전 조회마다 글자를 하나씩 비교했다.
    // 12-14 DD 맵 열기 표본: ApplyEvent 안 ffxMoveDecorationsPlus.Decode(효과 12만 5천 개, 사전 조회 약 50번씩)의 맨 안쪽 1위가
    // SpanHelpers.SequenceEqual(글자 비교). 키를 string.Intern 으로 바꾸면 글자 상수와 같은 객체가 되어 참조 비교에서 끝난다.
    // 같은 사전 객체 안에서 같은 순서로 다시 넣는다(다른 코드가 사전을 붙잡고 있어도 그대로, 열거 순서도 같음). 값은 그대로.
    internal static class KeyIntern
    {
        internal static bool Enabled = true;
        private static object doneFor, doneSettings;
        internal static int Keys, Infos;
        internal static bool EventsReady => GCS.levelEventsInfo != null && ReferenceEquals(GCS.levelEventsInfo, doneFor);

        // 메인 스레드, 이벤트를 만들기 전(맵 읽기 시작)에 부른다
        internal static void Ensure()
        {
            if (!Enabled) return;
            try
            {
                var a = GCS.levelEventsInfo;
                if (a != null && !ReferenceEquals(a, doneFor)) { Do(a); doneFor = a; }
                var s = GCS.settingsInfo;
                if (s != null && !ReferenceEquals(s, doneSettings)) { Do(s); doneSettings = s; }
            }
            catch (Exception e) { Lg.I("[이벤트 키] intern 실패: " + e.Message); }
        }

        private static readonly List<KeyValuePair<string, PropertyInfo>> tmp = new List<KeyValuePair<string, PropertyInfo>>();
        private static void Do(Dictionary<string, LevelEventInfo> d)
        {
            int before = Keys;
            foreach (var info in d.Values)
            {
                var p = info != null ? info.propertiesInfo : null;
                if (p == null || p.Count == 0) continue;
                bool need = false;
                foreach (var k in p.Keys) if (!ReferenceEquals(string.IsInterned(k), k)) { need = true; break; }
                if (!need) continue;
                tmp.Clear();
                foreach (var kv in p) tmp.Add(kv);
                p.Clear();
                foreach (var kv in tmp) p.Add(string.Intern(kv.Key), kv.Value);
                tmp.Clear();
                Keys += p.Count; Infos++;
            }
            if (Keys > before) Lg.I("[이벤트 키] 이벤트 정보 " + Infos + "개 키 " + Keys + "개를 글자 상수와 같은 문자열로 바꿈");
        }
    }
}
