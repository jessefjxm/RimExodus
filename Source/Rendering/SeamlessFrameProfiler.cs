using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace RimExodus
{
    /// <summary>
    /// 临时帧内剖析（2026-12-04 定位「MapComponentDraw 单帧 1300ms」用）。
    /// 只有 `%TEMP%\rex-perf-on` 存在时才工作，输出 `%TEMP%\rex-perf-draw.txt`，每帧一行。
    /// 定位完即删。
    /// </summary>
    internal static class SeamlessFrameProfiler
    {
        private static readonly Dictionary<string, double> totals = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> marks = new Dictionary<string, double>();
        private static readonly StringBuilder sb = new StringBuilder(256);
        private static double lastFlush = -1;
        private static bool enabledChecked;
        private static bool enabled;

        private static string FlagPath => Path.Combine(Path.GetTempPath(), "rex-perf-on");
        private static string OutPath => Path.Combine(Path.GetTempPath(), "rex-perf-draw.txt");

        internal static bool Enabled
        {
            get
            {
                if (!enabledChecked)
                {
                    enabledChecked = true;
                    try { enabled = File.Exists(FlagPath); } catch { enabled = false; }
                    if (enabled)
                    {
                        try { File.WriteAllText(OutPath, "# draw probe started " + DateTime.Now.ToString("HH:mm:ss") + "\n"); } catch { }
                    }
                }
                return enabled;
            }
        }

        internal static void Add(string key, double ms)
        {
            if (!Enabled) return;
            totals.TryGetValue(key, out var total);
            totals[key] = total + ms;
        }

        internal static void Begin(string key)
        {
            if (!Enabled) return;
            marks[key] = Stopwatch.GetTimestamp();
        }

        internal static void End(string key)
        {
            if (!Enabled) return;
            if (!marks.TryGetValue(key, out var start)) return;
            var delta = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            Add(key, delta);
            marks.Remove(key);
        }

        /// <summary>每帧末尾调一次：攒够 1 秒写一行。</summary>
        internal static void Flush()
        {
            if (!Enabled) return;
            var now = UnityEngine.Time.realtimeSinceStartup;
            if (lastFlush < 0) { lastFlush = now; return; }
            if (now - lastFlush < 1.0) return;
            sb.Clear();
            sb.Append("t=").Append(now.ToString("0.0"));
            foreach (var pair in totals) sb.Append(' ').Append(pair.Key).Append('=').Append(pair.Value.ToString("0.0"));
            sb.AppendLine();
            try { File.AppendAllText(OutPath, sb.ToString()); } catch { }
            totals.Clear();
            lastFlush = now;
        }
    }
}
