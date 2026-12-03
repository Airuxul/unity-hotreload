using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using CompilationAssembly = UnityEditor.Compilation.Assembly;

namespace Air.HotReload.Editor
{
    public static class HotReloadSettings
    {
        const string k_Enabled = "AirHotReload.Enabled";
        const string k_Verbose = "AirHotReload.Verbose";

        public static bool Enabled
        {
            get => EditorPrefs.GetBool(k_Enabled, true);
            set => EditorPrefs.SetBool(k_Enabled, value);
        }

        public static bool Verbose
        {
            get => EditorPrefs.GetBool(k_Verbose, false);
            set => EditorPrefs.SetBool(k_Verbose, value);
        }

        /// <summary>
        /// 哪些程序集参与热更。可在自己的 [InitializeOnLoad] 里替换。
        /// 默认：源码在 Assets/ 下，或在工程目录之外（file: 引用的本地包）；排除 PackageCache 与本插件自身。
        /// </summary>
        public static Func<CompilationAssembly, bool> AssemblyFilter = DefaultAssemblyFilter;

        public static bool DefaultAssemblyFilter(CompilationAssembly asm)
        {
            if (asm.sourceFiles.Length == 0) return false;
            if (asm.name == "com.air.HotReload.Editor" || asm.name == "com.air.HotReload.Runtime") return false;

            var path = PhysicalPath(asm.sourceFiles[0]);
            if (path.Contains("/Library/PackageCache/")) return false;
            if (path.StartsWith(ProjectRoot + "/Assets/", StringComparison.OrdinalIgnoreCase)) return true;
            return !path.StartsWith(ProjectRoot + "/", StringComparison.OrdinalIgnoreCase);
        }

        public static readonly string ProjectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/');

        public static string PhysicalPath(string unityPath)
        {
            return Path.GetFullPath(FileUtil.GetPhysicalPath(unityPath)).Replace('\\', '/');
        }
    }
}
