using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using CompilationAssembly = UnityEditor.Compilation.Assembly;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 热更设置，唯一来源是 UserSettings/AirHotReload.json（本机、本工程，不进版本库）。文件改了下次读取自动生效。
    /// 另有两个代码钩子：AssemblyFilter、RewriterPlugins，在自己的 [InitializeOnLoad] 里设置。
    /// </summary>
    public static class HotReloadSettings
    {
        [Serializable]
        sealed class Data
        {
            public bool enabled = true;
            public bool verbose;

            /// <summary>不参与热更的源文件，相对工程根目录的 glob（** 跨目录），如 Assets/Game/CodeEx/Protobuf/**。</summary>
            public string[] exclude = Array.Empty<string>();

            /// <summary>不参与热更的程序集名（在 AssemblyFilter 之后再排除）。</summary>
            public string[] excludeAssemblies = Array.Empty<string>();

            /// <summary>服务端改写插件 dll 路径（相对工程根目录或绝对路径）。</summary>
            public string[] rewriterPlugins = Array.Empty<string>();

            /// <summary>额外当作 Unity 消息的方法名：新增这些方法时提示不会被调用。</summary>
            public string[] unityMessages = Array.Empty<string>();
        }

        public static readonly string ProjectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/');

        static readonly string s_Path = Path.Combine(ProjectRoot, "UserSettings", "AirHotReload.json");
        static Data s_Data;
        static DateTime s_Stamp;

        static Data Current
        {
            get
            {
                var stamp = File.Exists(s_Path) ? File.GetLastWriteTimeUtc(s_Path) : DateTime.MinValue;
                if (s_Data != null && stamp == s_Stamp) return s_Data;
                var data = new Data();
                if (stamp != DateTime.MinValue)
                {
                    try
                    {
                        JsonUtility.FromJsonOverwrite(File.ReadAllText(s_Path), data);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[AirHotReload] 读取 {s_Path} 失败，按默认设置：{e.Message}");
                    }
                }
                s_Data = data;
                s_Stamp = stamp;
                return data;
            }
        }

        public static string FilePath => s_Path;

        /// <summary>设置文件不存在时按默认值写一份，方便手改。</summary>
        public static void EnsureFile()
        {
            if (File.Exists(s_Path)) return;
            _ = Current;
            Save();
        }

        static void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(s_Path));
            File.WriteAllText(s_Path, JsonUtility.ToJson(s_Data, true));
            s_Stamp = File.GetLastWriteTimeUtc(s_Path);
        }

        public static bool Enabled
        {
            get => Current.enabled;
            set
            {
                Current.enabled = value;
                Save();
            }
        }

        public static bool Verbose
        {
            get => Current.verbose;
            set
            {
                Current.verbose = value;
                Save();
            }
        }

        public static string[] Exclude => Current.exclude ?? Array.Empty<string>();

        public static string[] UnityMessages => Current.unityMessages ?? Array.Empty<string>();

        /// <summary>服务端改写插件：设置文件里的加上代码里注册的（RewriterPlugins），转成绝对路径。</summary>
        public static string[] AllRewriterPlugins => (Current.rewriterPlugins ?? Array.Empty<string>())
            .Select(p => Path.IsPathRooted(p) ? p : Path.Combine(ProjectRoot, p))
            .Concat(RewriterPlugins)
            .Select(p => Path.GetFullPath(p).Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        /// <summary>代码钩子：服务端改写插件 dll 的路径，变了会随下次 sync 生效。</summary>
        public static readonly List<string> RewriterPlugins = new List<string>();

        /// <summary>
        /// 代码钩子：哪些程序集参与热更。默认：源码在 Assets/ 下，或在工程目录之外（file: 引用的本地包）；排除 PackageCache 与本插件自身。
        /// 设置文件里的 excludeAssemblies 在它之后再排除。
        /// </summary>
        public static Func<CompilationAssembly, bool> AssemblyFilter = DefaultAssemblyFilter;

        public static bool DefaultAssemblyFilter(CompilationAssembly asm)
        {
            if (asm.sourceFiles.Length == 0) return false;
            if (asm.name == "com.air.UnityHotReload.Editor" || asm.name == "com.air.UnityHotReload.Runtime") return false;

            var path = PhysicalPath(asm.sourceFiles[0]);
            if (path.Contains("/Library/PackageCache/")) return false;
            if (path.StartsWith(ProjectRoot + "/Assets/", StringComparison.OrdinalIgnoreCase)) return true;
            return !path.StartsWith(ProjectRoot + "/", StringComparison.OrdinalIgnoreCase);
        }

        public static bool Participates(CompilationAssembly asm)
        {
            return AssemblyFilter(asm) && !(Current.excludeAssemblies ?? Array.Empty<string>()).Contains(asm.name);
        }

        public static string PhysicalPath(string unityPath)
        {
            return Path.GetFullPath(FileUtil.GetPhysicalPath(unityPath)).Replace('\\', '/');
        }
    }
}
