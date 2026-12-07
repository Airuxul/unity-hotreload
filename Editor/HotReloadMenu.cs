using System.IO;
using UnityEditor;

namespace Air.HotReload.Editor
{
    /// <summary>菜单 Tools/Air Hot Reload/。</summary>
    static class HotReloadMenu
    {
        const string k_Menu = "Tools/Air Hot Reload/";

        [MenuItem(k_Menu + "启用", false, 1)]
        static void ToggleEnabled() => HotReloadService.SetEnabled(!HotReloadSettings.Enabled);

        [MenuItem(k_Menu + "启用", true)]
        static bool ToggleEnabledValidate()
        {
            Menu.SetChecked(k_Menu + "启用", HotReloadSettings.Enabled);
            return true;
        }

        [MenuItem(k_Menu + "详细日志", false, 2)]
        static void ToggleVerbose() => HotReloadSettings.Verbose = !HotReloadSettings.Verbose;

        [MenuItem(k_Menu + "详细日志", true)]
        static bool ToggleVerboseValidate()
        {
            Menu.SetChecked(k_Menu + "详细日志", HotReloadSettings.Verbose);
            return true;
        }

        [MenuItem(k_Menu + "打开补丁目录", false, 20)]
        static void OpenPatchDir()
        {
            var dir = ServerSupervisor.OutputDir ?? Path.Combine(HotReloadSettings.ProjectRoot, "Temp", "AirHotReload");
            Directory.CreateDirectory(dir);
            EditorUtility.RevealInFinder(dir);
        }

        /// <summary>设置文件不存在时先写一份默认的再打开。</summary>
        [MenuItem(k_Menu + "打开设置文件", false, 21)]
        static void OpenSettings()
        {
            HotReloadSettings.EnsureFile();
            EditorUtility.RevealInFinder(HotReloadSettings.FilePath);
        }

        /// <summary>重新编译服务端并重启服务。Play 中重启会丢掉本轮 baseline，退出 Play 后再用。</summary>
        [MenuItem(k_Menu + "重新编译服务端", false, 40)]
        static void RebuildServer()
        {
            if (!HotReloadSettings.Enabled || !NativeDetour.IsSupported)
            {
                PatchReport.Warning("热更未启用或当前平台不支持");
                return;
            }
            if (ServerSupervisor.IsRestarting)
            {
                PatchReport.Warning("服务正在重启，稍后再试");
                return;
            }
            ServerSupervisor.Rebuild();
        }

        [MenuItem(k_Menu + "重新编译服务端", true)]
        static bool RebuildServerValidate() => !EditorApplication.isPlaying;
    }
}
