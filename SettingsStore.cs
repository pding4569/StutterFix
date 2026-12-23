using System;
using System.IO;
using System.Text;
using System.Xml.Serialization;
using UnityEngine;
using UnityModManagerNet;

namespace StutterFix
{
    // UMM 의 ModSettings.Save 는 new XmlSerializer(형식, null) 을 쓴다. 이 생성자는 만든 저장기를 기억하지 않아
    // 저장할 때마다 수십 ms 를 들여 코드를 새로 만들고 버린다. Load 가 이미 기억시킨 저장기(new XmlSerializer(형식))로 같은 내용을 쓴다.
    // 재생 중에 생긴 기록(맵별 기억)은 Later 로 미뤄 곡이 끝난 뒤에 쓴다.
    internal static class SettingsStore
    {
        private static bool pending;

        internal static byte[] Bytes(Settings s)
        {
            using (var m = new MemoryStream(65536))
            {
                using (var w = new StreamWriter(m, new UTF8Encoding(false))) new XmlSerializer(typeof(Settings)).Serialize(w, s);
                return m.ToArray();
            }
        }

        internal static void Write(Settings s, UnityModManager.ModEntry entry)
        {
            string path = s.GetPath(entry);
            try { File.WriteAllBytes(path, Bytes(s)); }   // 다 만든 뒤에 쓴다: 만들다 실패해도 앞 파일이 남는다
            catch (Exception e) { entry.Logger.Error("Can't save " + path + "."); entry.Logger.LogException(e); }
        }

        internal static void Install() { Application.quitting -= Flush; Application.quitting += Flush; }
        internal static void Uninstall() { Application.quitting -= Flush; Flush(); }

        internal static void Later() { pending = true; }
        internal static void Tick() { if (pending && Hitch.Calm) Flush(); }   // 골인 프레임에 저장하지 않게 연출이 끝난 뒤에(4개 맵에서 1~2.4ms)
        internal static void Flush()
        {
            if (!pending) return; pending = false;
            try { if (Main.Config != null) Main.Config.Save(Main.Entry); } catch { }
        }

#if DEV || AUTOTEST
        // 원래 저장과 바이트까지 같은지, 각각 얼마나 걸리는지
        internal static string Check()
        {
            var c = Main.Config; string path = c.GetPath(Main.Entry); byte[] before = File.ReadAllBytes(path);
            try
            {
                double ms(Action a) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); a(); return (System.Diagnostics.Stopwatch.GetTimestamp() - t) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; }
                double o1 = ms(() => UnityModManager.ModSettings.Save(c, Main.Entry)); byte[] old = File.ReadAllBytes(path);
                double o2 = ms(() => UnityModManager.ModSettings.Save(c, Main.Entry));
                double n1 = ms(() => Write(c, Main.Entry)); byte[] now = File.ReadAllBytes(path); double n2 = ms(() => Write(c, Main.Entry));
                bool same = old.Length == now.Length; if (same) for (int i = 0; i < old.Length; i++) if (old[i] != now[i]) { same = false; break; }
                return FormattableString.Invariant($"원래 {o1:F1}/{o2:F1}ms, 새 {n1:F1}/{n2:F1}ms, 바이트 {old.Length}/{now.Length} ") + (same ? "같음" : "다름");
            }
            finally { File.WriteAllBytes(path, before); }
        }
#endif
    }
}
