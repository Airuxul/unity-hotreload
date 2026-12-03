using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 生命周期：进 Play 启动服务（baseline = 此刻的源码），退出 Play 停服务并还原全部方法。
    /// 依赖 Preferences › Script Changes While Playing = Recompile After Finished Playing。
    /// </summary>
    [InitializeOnLoad]
    public static class HotReloadService
    {
        const string k_Tag = "[AirHotReload] ";
        const string k_Menu = "Tools/Air Hot Reload/";
        const int k_RecompileAfterFinishedPlaying = 1;

        [Serializable]
        sealed class Config
        {
            public int parentPid;
            public string projectRoot;
            public string outputDir;
            public string runtimeDll;
            public string sessionId;
            public bool verbose;
            public AssemblyConfig[] assemblies;
            public string[] rewriterPlugins = Array.Empty<string>();
        }

        [Serializable]
        sealed class AssemblyConfig
        {
            public string name;
            public string outputPath;
            public string[] sourceFiles;
            public string[] defines;
            public string[] references;
            public string langVersion;
            public bool allowUnsafe;
        }

        /// <summary>补丁应用后触发（在 IHotReloadListener 之后）。</summary>
        public static event Action<PatchInfo> PatchApplied;

        /// <summary>服务端改写插件 dll 的路径，进 Play 前设置。</summary>
        public static readonly List<string> RewriterPlugins = new List<string>();

        static ServerProcess s_Server;
        static Task<(bool ok, string log)> s_BuildTask;
        static List<IHotReloadListener> s_Listeners;
        static string s_OutputDir;

        public static bool IsRunning => s_Server != null && s_Server.IsRunning;

        static HotReloadService()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
        }

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            switch (change)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    if (HotReloadSettings.Enabled) Begin();
                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    Stop();
                    PatchApplier.RestoreAll();
                    break;
            }
        }

        static void Begin()
        {
            if (!NativeDetour.IsSupported)
            {
                Debug.LogWarning(k_Tag + "目前只支持 Windows x64 编辑器，本次不启用");
                return;
            }
            if (EditorPrefs.GetInt("ScriptCompilationDuringPlay", -1) != k_RecompileAfterFinishedPlaying)
            {
                Debug.LogWarning(k_Tag + "请把 Preferences › General › Script Changes While Playing 设为 Recompile After Finished Playing，否则 Play 中改代码会触发编译打断热更");
            }
            if (CompilationPipeline.codeOptimization == CodeOptimization.Release)
            {
                Debug.LogWarning(k_Tag + "当前是 Release 代码优化，小方法可能被内联导致改动不生效，建议切到 Debug");
            }

            ServerProcess.ResolvePaths();
            s_BuildTask = ServerProcess.NeedsBuild()
                ? Task.Run(() =>
                {
                    var ok = ServerProcess.Build(out var log);
                    return (ok, log);
                })
                : Task.FromResult((true, (string)null));
            EditorApplication.update -= Update;
            EditorApplication.update += Update;
        }

        static void StartServer()
        {
            var session = Guid.NewGuid().ToString("N").Substring(0, 8);
            s_OutputDir = Path.Combine(HotReloadSettings.ProjectRoot, "Temp", "AirHotReload", session);
            Directory.CreateDirectory(s_OutputDir);

            var config = BuildConfig(session);
            var configPath = Path.Combine(s_OutputDir, "config.json");
            File.WriteAllText(configPath, JsonUtility.ToJson(config));

            s_Server = new ServerProcess();
            s_Server.Start(configPath);
            Log($"启动热更服务，{config.assemblies.Length} 个程序集");
        }

        static Config BuildConfig(string session)
        {
            var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .Where(a => HotReloadSettings.AssemblyFilter(a))
                .Select(a => new AssemblyConfig
                {
                    name = a.name,
                    outputPath = a.outputPath,
                    sourceFiles = a.sourceFiles.Select(HotReloadSettings.PhysicalPath).ToArray(),
                    defines = a.defines,
                    references = a.allReferences.Select(HotReloadSettings.PhysicalPath).ToArray(),
                    langVersion = a.compilerOptions.LanguageVersion,
                    allowUnsafe = a.compilerOptions.AllowUnsafeCode,
                })
                .ToArray();

            return new Config
            {
                parentPid = System.Diagnostics.Process.GetCurrentProcess().Id,
                projectRoot = HotReloadSettings.ProjectRoot,
                outputDir = s_OutputDir,
                runtimeDll = "Library/ScriptAssemblies/com.air.HotReload.Runtime.dll",
                sessionId = session,
                verbose = HotReloadSettings.Verbose,
                assemblies = assemblies,
                rewriterPlugins = RewriterPlugins.ToArray(),
            };
        }

        static void Update()
        {
            if (s_BuildTask != null)
            {
                if (!s_BuildTask.IsCompleted) return;
                var (ok, log) = s_BuildTask.Result;
                s_BuildTask = null;
                if (!ok)
                {
                    Debug.LogError(k_Tag + "热更服务编译失败：\n" + log);
                    EditorApplication.update -= Update;
                    return;
                }
                StartServer();
            }

            if (s_Server == null) return;
            while (s_Server != null && s_Server.Messages.TryDequeue(out var msg))
            {
                Handle(msg);
            }
        }

        static void Handle(ServerMessage msg)
        {
            switch (msg.type)
            {
                case "ready":
                    Log($"服务就绪：{msg.message}（{msg.ms} ms）");
                    break;
                case "log":
                case "stderr":
                    if (HotReloadSettings.Verbose) Debug.Log(k_Tag + msg.message);
                    break;
                case "compiling":
                    if (HotReloadSettings.Verbose) Debug.Log(k_Tag + $"编译补丁 {msg.assembly}: {string.Join(", ", (msg.files ?? Array.Empty<string>()).Select(Path.GetFileName))}");
                    break;
                case "empty":
                {
                    var restored = PatchApplier.RestoreAssembly(msg.assembly);
                    Debug.Log(k_Tag + $"#{msg.id} {msg.assembly}：没有可热更的改动"
                              + (restored.Count > 0 ? $"，{restored.Count} 个方法恢复原实现" : "") + $"（{FileList(msg)}）" + WarningText(msg));
                    if (restored.Count > 0)
                    {
                        NotifyListeners(new PatchInfo { Id = msg.id, Assembly = msg.assembly, Files = msg.files ?? Array.Empty<string>(), Warnings = msg.warnings ?? Array.Empty<string>(), CompileMs = msg.ms, RestoredMethods = restored });
                    }
                    break;
                }
                case "patch":
                    ApplyPatch(msg);
                    break;
                case "error":
                    Debug.LogError(k_Tag + $"#{msg.id} {msg.assembly} 补丁编译失败（{FileList(msg)}）：\n" + string.Join("\n", msg.errors ?? Array.Empty<string>())
                                   + (string.IsNullOrEmpty(msg.source) ? "" : "\n补丁源码：" + msg.source) + WarningText(msg));
                    break;
                case "fatal":
                    Debug.LogError(k_Tag + msg.message);
                    break;
                case "exited":
                    if (EditorApplication.isPlaying) Debug.LogWarning(k_Tag + "热更服务已退出");
                    s_Server?.Dispose();
                    s_Server = null;
                    break;
            }
        }

        static void ApplyPatch(ServerMessage msg)
        {
            var info = new PatchInfo
            {
                Id = msg.id,
                Assembly = msg.assembly,
                Files = msg.files ?? Array.Empty<string>(),
                Warnings = msg.warnings ?? Array.Empty<string>(),
                CompileMs = msg.ms,
            };
            var errors = new List<string>();
            try
            {
                PatchApplier.Apply(info, msg.dll, msg.pdb, errors);
            }
            catch (Exception e)
            {
                errors.Add(e.ToString());
            }

            var summary = $"#{msg.id} {msg.assembly}：{info.PatchedMethods.Count} 个方法生效"
                          + (info.RestoredMethods.Count > 0 ? $"，{info.RestoredMethods.Count} 个恢复原实现" : "")
                          + $"（编译 {msg.ms} ms，应用 {info.ApplyMs} ms）{FileList(msg)}";
            if (errors.Count > 0)
            {
                Debug.LogError(k_Tag + summary + "\n" + string.Join("\n", errors) + "\n补丁源码：" + msg.source);
            }
            else
            {
                Debug.Log(k_Tag + summary + (HotReloadSettings.Verbose ? "\n" + string.Join("\n", info.PatchedMethods.Select(m => m.DeclaringType?.Name + "." + m.Name)) : ""));
            }
            if (info.Warnings.Length > 0) Debug.LogWarning(k_Tag + $"#{msg.id} 以下改动未生效：\n" + string.Join("\n", info.Warnings));

            NotifyListeners(info);
        }

        static void NotifyListeners(PatchInfo info)
        {
            if (s_Listeners == null)
            {
                s_Listeners = new List<IHotReloadListener>();
                foreach (var t in TypeCache.GetTypesDerivedFrom<IHotReloadListener>())
                {
                    if (t.IsAbstract || t.IsInterface || t.GetConstructor(Type.EmptyTypes) == null) continue;
                    s_Listeners.Add((IHotReloadListener)Activator.CreateInstance(t));
                }
            }
            foreach (var l in s_Listeners)
            {
                try { l.OnPatchApplied(info); }
                catch (Exception e) { Debug.LogException(e); }
            }
            try { PatchApplied?.Invoke(info); }
            catch (Exception e) { Debug.LogException(e); }
        }

        static string FileList(ServerMessage msg) => string.Join(", ", (msg.files ?? Array.Empty<string>()).Select(Path.GetFileName));

        static string WarningText(ServerMessage msg)
        {
            return msg.warnings == null || msg.warnings.Length == 0 ? "" : "\n未生效的改动：\n" + string.Join("\n", msg.warnings);
        }

        static void Log(string message) => Debug.Log(k_Tag + message);

        static void Stop()
        {
            EditorApplication.update -= Update;
            s_BuildTask = null;
            s_Server?.Dispose();
            s_Server = null;
        }

        [MenuItem(k_Menu + "启用", false, 1)]
        static void ToggleEnabled()
        {
            HotReloadSettings.Enabled = !HotReloadSettings.Enabled;
            if (!HotReloadSettings.Enabled) Stop();
            else if (EditorApplication.isPlaying) Begin();
        }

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
            var dir = s_OutputDir ?? Path.Combine(HotReloadSettings.ProjectRoot, "Temp", "AirHotReload");
            Directory.CreateDirectory(dir);
            EditorUtility.RevealInFinder(dir);
        }

        [MenuItem(k_Menu + "重新编译服务端", false, 21)]
        static void RebuildServer()
        {
            var ok = ServerProcess.Build(out var log);
            if (ok) Debug.Log(k_Tag + "服务端编译完成");
            else Debug.LogError(k_Tag + "服务端编译失败：\n" + log);
        }
    }
}
