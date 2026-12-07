using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 热更入口：打开工程后由 ServerSupervisor 启动并连上常驻服务；进 Play 发 begin，退 Play 发 end 并还原全部方法；
    /// 收到补丁交给 PatchApplier，结果经 PatchReport 输出、再通知 IHotReloadListener。
    /// 依赖 Preferences › Script Changes While Playing = Recompile After Finished Playing。
    /// </summary>
    [InitializeOnLoad]
    public static class HotReloadService
    {
        const int k_RecompileAfterFinishedPlaying = 1;

        static List<IHotReloadListener> s_Listeners;

        /// <summary>收到本轮 begin 的回执后才应用补丁。</summary>
        static bool s_Active;

        public static bool IsRunning => ServerSupervisor.IsConnected;

        static HotReloadService()
        {
            if (Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess()) return;
            ServerSupervisor.CanRun = () => CanRun;
            ServerSupervisor.OnMessage = Handle;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += ServerSupervisor.Disconnect;
            EditorApplication.quitting += Shutdown;
            EditorApplication.update += ServerSupervisor.Update;
            EditorApplication.delayCall += ServerSupervisor.Ensure;
        }

        static bool CanRun => HotReloadSettings.Enabled && NativeDetour.IsSupported;

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            switch (change)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    if (HotReloadSettings.Enabled) Begin();
                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    s_Active = false;
                    ServerSupervisor.DropQueued(AirHRCommands.Begin);
                    ServerSupervisor.Post(AirHRCommands.End);
                    PatchApplier.RestoreAll();
                    break;
            }
        }

        static void Begin()
        {
            if (!NativeDetour.IsSupported)
            {
                PatchReport.Warning("目前只支持 Windows x64 编辑器，本次不启用");
                return;
            }
            if (EditorPrefs.GetInt("ScriptCompilationDuringPlay", -1) != k_RecompileAfterFinishedPlaying)
            {
                PatchReport.Warning("请把 Preferences › General › Script Changes While Playing 设为 Recompile After Finished Playing，否则 Play 中改代码会触发编译打断热更");
            }
            if (CompilationPipeline.codeOptimization == CodeOptimization.Release)
            {
                PatchReport.Warning("当前是 Release 代码优化，小方法可能被内联导致改动不生效，建议切到 Debug");
            }
            if (ServerSupervisor.IsFailed)
            {
                PatchReport.Warning("热更服务不可用，本次 Play 不热更（菜单 重新编译服务端 可重试）");
                return;
            }

            s_Active = false;
            ServerSupervisor.Post(new AirHRCommand { cmd = AirHRCommands.Begin, serial = ServerSupervisor.NextPlaySerial() });
            ServerSupervisor.Ensure();
        }

        static void Handle(AirHRMessage msg)
        {
            switch (msg.type)
            {
                case AirHRMessages.Ready:
                    PatchReport.Verbose($"服务就绪：{msg.message}（{msg.ms} ms）");
                    break;
                case AirHRMessages.Synced:
                    PatchReport.Verbose($"已同步编译结果：{msg.message}（{msg.ms} ms）");
                    break;
                case AirHRMessages.Warm:
                    PatchReport.Verbose($"预热完成 {msg.assembly}（{msg.ms} ms，{msg.message}）");
                    break;
                case AirHRMessages.Begun:
                    s_Active = EditorApplication.isPlaying;
                    PatchReport.Verbose($"开始 Play：{msg.message}（{msg.ms} ms）");
                    break;
                case AirHRMessages.Log:
                    PatchReport.Verbose(msg.message);
                    break;
                case AirHRMessages.Compiling:
                    if (s_Active) PatchReport.Verbose($"编译补丁 {msg.assembly}: {PatchReport.FileList(msg.files)}");
                    break;
                case AirHRMessages.Empty:
                    if (s_Active) OnEmpty(msg);
                    break;
                case AirHRMessages.Patch:
                    if (s_Active) OnPatch(msg);
                    break;
                case AirHRMessages.Skipped:
                    if (s_Active) PatchReport.Skipped(msg);
                    break;
                case AirHRMessages.Error:
                    if (s_Active) PatchReport.CompileFailed(msg);
                    break;
                case AirHRMessages.Fatal:
                    PatchReport.Error(msg.message + $"\n日志见 {ServerSupervisor.ServerLogPath}");
                    break;
            }
        }

        static AirHRPatchInfo InfoOf(AirHRMessage msg) => new AirHRPatchInfo
        {
            Id = msg.id,
            Assembly = msg.assembly,
            Files = msg.files ?? Array.Empty<string>(),
            Notices = msg.notices ?? Array.Empty<AirHRNotice>(),
            ChangedTypes = msg.types ?? Array.Empty<string>(),
            CompileMs = msg.ms,
        };

        static void OnEmpty(AirHRMessage msg)
        {
            var info = InfoOf(msg);
            PatchApplier.RestoreAssembly(msg.assembly, info);
            PatchReport.Empty(msg, info.RestoredMethods.Count);
            if (info.RestoredMethods.Count > 0) NotifyListeners(info);
        }

        static void OnPatch(AirHRMessage msg)
        {
            var info = InfoOf(msg);
            var errors = new List<string>();
            try
            {
                PatchApplier.Apply(info, msg.dll, msg.pdb, errors);
            }
            catch (Exception e)
            {
                errors.Add(e.ToString());
            }
            PatchReport.Applied(msg, info, errors);
            NotifyListeners(info);
        }

        static void NotifyListeners(AirHRPatchInfo info)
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
        }

        /// <summary>Unity 退出或关闭热更：让服务进程退出。</summary>
        static void Shutdown()
        {
            ServerSupervisor.Shutdown();
            s_Active = false;
        }

        /// <summary>切换启用（菜单用）。关闭时让服务退出并还原全部方法。</summary>
        public static void SetEnabled(bool enabled)
        {
            HotReloadSettings.Enabled = enabled;
            if (!enabled)
            {
                Shutdown();
                PatchApplier.RestoreAll();
                return;
            }
            ServerSupervisor.ResetFailures();
            if (EditorApplication.isPlaying) Begin();
            else ServerSupervisor.Ensure();
        }
    }
}
