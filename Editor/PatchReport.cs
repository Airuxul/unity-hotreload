using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace Air.HotReload.Editor
{
    /// <summary>热更在 Console 里的全部输出。</summary>
    static class PatchReport
    {
        const string k_Tag = "[AirHotReload] ";

        public static void Info(string message) => Debug.Log(k_Tag + message);

        public static void Verbose(string message)
        {
            if (HotReloadSettings.Verbose) Debug.Log(k_Tag + message);
        }

        public static void Warning(string message) => Debug.LogWarning(k_Tag + message);

        public static void Error(string message) => Debug.LogError(k_Tag + message);

        public static string FileList(string[] files) => string.Join(", ", (files ?? Array.Empty<string>()).Select(Path.GetFileName));

        static string NoticeText(IEnumerable<AirHRNotice> notices) => string.Join("\n", notices.Select(n => n.ToString()));

        public static void Applied(AirHRMessage msg, AirHRPatchInfo info, List<string> errors)
        {
            var summary = $"#{msg.id} {msg.assembly}：{info.PatchedMethods.Count} 个方法生效"
                          + (info.RestoredMethods.Count > 0 ? $"，{info.RestoredMethods.Count} 个恢复原实现" : "")
                          + $"（编译 {msg.ms} ms，应用 {info.ApplyMs} ms）{FileList(msg.files)}";
            if (errors.Count > 0)
            {
                Error(summary + "\n" + string.Join("\n", errors) + "\n补丁源码：" + msg.source);
            }
            else
            {
                Info(summary + (HotReloadSettings.Verbose ? "\n" + string.Join("\n", info.PatchedMethods.Select(m => m.DeclaringType?.Name + "." + m.Name)) : ""));
            }
            if (info.Notices.Length > 0) Warning($"#{msg.id} 以下改动未生效：\n" + NoticeText(info.Notices));
        }

        public static void Empty(AirHRMessage msg, int restored)
        {
            Info($"#{msg.id} {msg.assembly}：没有可热更的改动" + (restored > 0 ? $"，{restored} 个方法恢复原实现" : "") + $"（{FileList(msg.files)}）");
            if (msg.notices != null && msg.notices.Length > 0) Warning($"#{msg.id} 以下改动未生效：\n" + NoticeText(msg.notices));
        }

        public static void Skipped(AirHRMessage msg)
        {
            Warning($"{msg.assembly}：以下改动未热更：\n" + NoticeText(msg.notices ?? Array.Empty<AirHRNotice>()));
        }

        public static void CompileFailed(AirHRMessage msg)
        {
            Error($"#{msg.id} {msg.assembly} 补丁编译失败（{FileList(msg.files)}）：\n" + string.Join("\n", msg.errors ?? Array.Empty<string>())
                  + (string.IsNullOrEmpty(msg.source) ? "" : "\n补丁源码：" + msg.source)
                  + (msg.notices != null && msg.notices.Length > 0 ? "\n未生效的改动：\n" + NoticeText(msg.notices) : ""));
        }
    }
}
