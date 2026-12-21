using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ADOFAI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace StutterFix
{
    internal static class EditorPanelLazyDump
    {
        private static scnEditor requestedEditor;
        private static string requestedFile;
        private static int readyFrame;

        // Flush once, then let deferred Unity Destroy/layout work settle before recording.
        internal static bool Step(string filename)
        {
            var editor = scnEditor.instance;
            if (!editor || !editor.levelEventsPanel || !editor.settingsPanel) throw new InvalidOperationException("paneldump: 편집기가 필요함");
            if (editor.isLoading || editor.playMode || Hitch.Playing) return false;
            filename = filename.Trim();
            if (string.IsNullOrEmpty(filename) || filename != Path.GetFileName(filename) || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || filename == "." || filename == "..") throw new ArgumentException("paneldump <모드 폴더 안 파일이름>");
            if (requestedFile == null)
            {
                EditorPanelLazy.FlushAll();
                requestedEditor = editor;
                requestedFile = filename;
                readyFrame = Time.frameCount + 2;
                return false;
            }
            if (!ReferenceEquals(editor, requestedEditor) || filename != requestedFile)
            {
                Reset();
                throw new InvalidOperationException("paneldump 도중 편집기/파일이 바뀜");
            }
            if (Time.frameCount < readyFrame) return false;
            try
            {
                var result = new StringBuilder("paneldump v1\n");
                Inspector(result, "levelEventsPanel", editor.levelEventsPanel);
                Inspector(result, "settingsPanel", editor.settingsPanel);
                string path = Path.Combine(Main.Entry.Path, filename);
                File.WriteAllText(path, result.ToString(), new UTF8Encoding(false));
                Lg.I("[편집기 패널] paneldump 저장: " + path);
                return true;
            }
            finally { Reset(); }
        }

        internal static void Reset() { requestedEditor = null; requestedFile = null; readyFrame = 0; }

        private static void Inspector(StringBuilder output, string name, InspectorPanel inspector)
        {
            if (inspector.panelsList == null) throw new InvalidOperationException(name + ": Init 전");
            output.Append("inspector ").Append(name).Append(" count=").Append(inspector.panelsList.Count).Append('\n');
            for (int i = 0; i < inspector.panelsList.Count; i++)
            {
                var panel = inspector.panelsList[i];
                if (!panel) throw new InvalidOperationException(name + ": 파괴된 패널 " + i);
                output.Append("panel ").Append(i).Append(' ').Append(panel.levelEventType).Append(" keys=");
                Strings(output, panel.properties.Keys);
                output.Append(" tabs=");
                Strings(output, panel.tabButtons.Keys);
                output.Append('\n');
                Tree(output, panel.transform, "panel");
                if (panel.tabContainer) Tree(output, panel.tabContainer, "subtabs");
            }
            Tree(output, inspector.tabs, "inspector-tabs");
        }

        private static void Tree(StringBuilder output, Transform node, string path)
        {
            output.Append("node ").Append(path).Append(" name=").Append(Q(node.name)).Append(" sibling=").Append(node.GetSiblingIndex())
                .Append(" active=").Append(node.gameObject.activeSelf).Append(" hierarchy=").Append(node.gameObject.activeInHierarchy).Append(" components=");
            var components = node.GetComponents<Component>();
            Strings(output, components.Select(c => c ? c.GetType().FullName : "<missing>"));
            if (node is RectTransform rect)
            {
                output.Append(" pos=").Append(V(rect.anchoredPosition)).Append(" size=").Append(V(rect.sizeDelta))
                    .Append(" min=").Append(V(rect.anchorMin)).Append(" max=").Append(V(rect.anchorMax)).Append(" pivot=").Append(V(rect.pivot));
            }
            output.Append('\n');
            foreach (var component in components)
            {
                if (component is TMP_Text tmp) output.Append("  TMP_Text ").Append(Q(tmp.text)).Append('\n');
                if (component is Text text) output.Append("  Text ").Append(Q(text.text)).Append('\n');
                if (component is Property property) output.Append("  Property key=").Append(Q(property.key)).Append(" helpExists=").Append(property.helpExists).Append('\n');
                if (component is TweakableDropdown tweakable)
                {
                    output.Append("  TweakableDropdown values=");
                    Strings(output, tweakable.itemValues);
                    output.Append(" items=");
                    Strings(output, tweakable.items.Select(item => item.value));
                    output.Append('\n');
                }
                if (component is Dropdown dropdown)
                {
                    output.Append("  Dropdown options=");
                    Strings(output, dropdown.options.Select(option => option.text));
                    output.Append('\n');
                }
                if (component is TMP_Dropdown tmpDropdown)
                {
                    output.Append("  TMP_Dropdown options=");
                    Strings(output, tmpDropdown.options.Select(option => option.text));
                    output.Append('\n');
                }
            }
            for (int i = 0; i < node.childCount; i++) Tree(output, node.GetChild(i), path + "/" + i);
        }

        private static string Q(string value) => value == null ? "null" : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
        private static string V(Vector2 value) => value.x.ToString("R", CultureInfo.InvariantCulture) + "," + value.y.ToString("R", CultureInfo.InvariantCulture);
        private static void Strings(StringBuilder output, IEnumerable<string> values)
        {
            output.Append('[');
            bool first = true;
            foreach (string value in values) { if (!first) output.Append(','); first = false; output.Append(Q(value)); }
            output.Append(']');
        }
    }
}
