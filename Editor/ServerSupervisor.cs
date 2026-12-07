using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 服务进程的看护：连上已有进程或重启（按需先编译），断线重连，命令排队补发。
    /// 状态存 SessionState：跨域重载保留、Unity 退出即清空，正好和服务进程同寿命。
    /// </summary>
    static class ServerSupervisor
    {
        const int k_MaxRestarts = 3;
        const double k_StopTimeout = 3;
        const double k_StartTimeout = 20;

        const string k_Pid = "AirHR.pid";
        const string k_Port = "AirHR.port";
        const string k_Token = "AirHR.token";
        const string k_Session = "AirHR.session";
        const string k_Build = "AirHR.build";
        const string k_Restarts = "AirHR.restarts";
        const string k_Synced = "AirHR.synced";
        const string k_PlaySerial = "AirHR.playSerial";

        enum Phase
        {
            Idle,
            Stopping,
            Building,
            Starting,
            Connected,
            Failed,
        }

        static Phase s_Phase;
        static ServerConnection s_Conn;
        static readonly List<AirHRCommand> s_Outbox = new List<AirHRCommand>();
        static Task<(bool ok, string log)> s_BuildTask;
        static bool s_ForceBuild;
        static double s_Deadline;
        static int s_StoppingPid;

        /// <summary>收到的消息（主线程）。连接管理用的消息先在这里处理，其余原样交出去。</summary>
        public static Action<AirHRMessage> OnMessage;

        /// <summary>能不能用：设置里启用、平台支持，且所有运行条件都由调用方先判断。</summary>
        public static Func<bool> CanRun = () => true;

        public static bool IsConnected => s_Phase == Phase.Connected;
        public static bool IsFailed => s_Phase == Phase.Failed;
        public static bool IsRestarting => s_Phase == Phase.Stopping || s_Phase == Phase.Building || s_Phase == Phase.Starting;

        static int Restarts
        {
            get => SessionState.GetInt(k_Restarts, 0);
            set => SessionState.SetInt(k_Restarts, value);
        }

        static string Session => SessionState.GetString(k_Session, "");

        public static string OutputDir => Session.Length == 0 ? null : ServerConfigFactory.OutputDir(Session);

        public static string ServerLogPath => OutputDir == null ? null : Path.Combine(OutputDir, "server.log");

        public static int PlaySerial => SessionState.GetInt(k_PlaySerial, 0);

        public static int NextPlaySerial()
        {
            var serial = PlaySerial + 1;
            SessionState.SetInt(k_PlaySerial, serial);
            return serial;
        }

        /// <summary>连上已有的服务进程；进程不在、版本不对或连不上就重启。</summary>
        public static void Ensure()
        {
            if (s_Phase != Phase.Idle || !CanRun()) return;

            ServerBuild.ResolvePaths();
            var pid = SessionState.GetInt(k_Pid, 0);
            var reusable = !s_ForceBuild
                           && ServerBuild.IsAlive(pid)
                           && SessionState.GetString(k_Build, "") == ServerBuild.BuildStamp
                           && !ServerBuild.NeedsBuild();
            var port = SessionState.GetInt(k_Port, 0);
            if (reusable && port == 0)
            {
                // 域重载时服务还在启动：接着等端口文件，别再起一个
                s_Deadline = EditorApplication.timeSinceStartup + k_StartTimeout;
                s_Phase = Phase.Starting;
                return;
            }
            if (reusable && TryConnect(port))
            {
                OnConnected();
                return;
            }
            Restart();
        }

        static bool TryConnect(int port)
        {
            if (port <= 0) return false;
            var conn = new ServerConnection();
            if (!conn.Connect(port, SessionState.GetString(k_Token, "")))
            {
                conn.Dispose();
                return false;
            }
            s_Conn = conn;
            return true;
        }

        static void OnConnected()
        {
            s_Phase = Phase.Connected;
            // 编译结果或配置比服务端手里那份新才同步
            var config = ServerConfigFactory.Create(Session, SessionState.GetString(k_Token, ""));
            var stamp = ServerConfigFactory.SyncStamp(config);
            if (stamp != SessionState.GetString(k_Synced, ""))
            {
                var path = ServerConfigFactory.Write(config, "sync.json");
                SendNow(new AirHRCommand { cmd = AirHRCommands.Sync, config = path });
                SessionState.SetString(k_Synced, stamp);
            }
            // 退 Play 时的 end 可能因为断线没发出去
            if (!EditorApplication.isPlayingOrWillChangePlaymode) SendNow(new AirHRCommand { cmd = AirHRCommands.End });

            var pending = s_Outbox.ToArray();
            s_Outbox.Clear();
            foreach (var cmd in pending) Post(cmd);
        }

        /// <summary>先让旧进程退出（它锁着服务端 dll，重新编译前必须退），再按需编译、启动新进程。</summary>
        static void Restart()
        {
            if (++Restarts > k_MaxRestarts)
            {
                s_Phase = Phase.Failed;
                if (Restarts == k_MaxRestarts + 1)
                {
                    PatchReport.Error($"热更服务连续 {k_MaxRestarts} 次启动或连接失败，已停用。日志见 {ServerLogPath ?? "Temp/AirHotReload/<session>/server.log"}；修好后点菜单 重新编译服务端 重试");
                }
                return;
            }

            DisposeConnection();
            var pid = SessionState.GetInt(k_Pid, 0);
            SessionState.EraseInt(k_Pid);
            if (ServerBuild.IsAlive(pid) && TryConnect(SessionState.GetInt(k_Port, 0)))
            {
                SendExit();
                s_StoppingPid = pid;
                s_Deadline = EditorApplication.timeSinceStartup + k_StopTimeout;
                s_Phase = Phase.Stopping;
                return;
            }
            // 连不上的旧进程不按 pid 杀：pid 可能已被别的进程复用；它会在 Unity 退出时自己退出
            AfterStopped();
        }

        static void AfterStopped()
        {
            if (s_ForceBuild || ServerBuild.NeedsBuild())
            {
                s_BuildTask = Task.Run(() =>
                {
                    var ok = ServerBuild.Build(out var log);
                    return (ok, log);
                });
                s_Phase = Phase.Building;
                return;
            }
            StartNew();
        }

        static void StartNew()
        {
            s_ForceBuild = false;
            SessionState.SetString(k_Session, Guid.NewGuid().ToString("N").Substring(0, 8));
            SessionState.SetString(k_Token, Guid.NewGuid().ToString("N"));
            var config = ServerConfigFactory.Create(Session, SessionState.GetString(k_Token, ""));
            Directory.CreateDirectory(config.outputDir);
            if (File.Exists(config.portFile)) File.Delete(config.portFile);
            var configPath = ServerConfigFactory.Write(config, "config.json");

            int pid;
            try
            {
                pid = ServerBuild.StartProcess(configPath);
            }
            catch (Exception e)
            {
                pid = 0;
                PatchReport.Error("无法启动热更服务（需要安装 .NET 8 并加入 PATH）: " + e.Message);
            }
            if (pid <= 0)
            {
                s_Phase = Phase.Failed;
                return;
            }

            SessionState.SetInt(k_Pid, pid);
            SessionState.SetInt(k_Port, 0);
            SessionState.SetString(k_Build, ServerBuild.BuildStamp);
            SessionState.SetString(k_Synced, ServerConfigFactory.SyncStamp(config));
            s_Deadline = EditorApplication.timeSinceStartup + k_StartTimeout;
            s_Phase = Phase.Starting;
            PatchReport.Verbose($"启动热更服务 pid={pid}，{config.assemblies.Length} 个程序集");
        }

        public static void Update()
        {
            switch (s_Phase)
            {
                case Phase.Stopping:
                    if (!ServerBuild.IsAlive(s_StoppingPid) || EditorApplication.timeSinceStartup > s_Deadline) AfterStopped();
                    break;
                case Phase.Building:
                    if (!s_BuildTask.IsCompleted) break;
                    var (ok, log) = s_BuildTask.Result;
                    s_BuildTask = null;
                    if (ok)
                    {
                        StartNew();
                    }
                    else
                    {
                        s_Phase = Phase.Failed;
                        PatchReport.Error("热更服务编译失败：\n" + log);
                    }
                    break;
                case Phase.Starting:
                    PollStarting();
                    break;
            }

            while (s_Conn != null && s_Conn.Messages.TryDequeue(out var msg))
            {
                Handle(msg);
            }
        }

        static void PollStarting()
        {
            var portFile = Path.Combine(OutputDir, "port");
            if (File.Exists(portFile) && int.TryParse(File.ReadAllText(portFile).Trim(), out var port))
            {
                SessionState.SetInt(k_Port, port);
                if (TryConnect(port))
                {
                    OnConnected();
                    return;
                }
            }
            else if (ServerBuild.IsAlive(SessionState.GetInt(k_Pid, 0)) && EditorApplication.timeSinceStartup < s_Deadline)
            {
                return;
            }
            Restart();
        }

        static void Handle(AirHRMessage msg)
        {
            switch (msg.type)
            {
                case AirHRMessages.Ready:
                case AirHRMessages.Synced:
                case AirHRMessages.Warm:
                    Restarts = 0;
                    break;
                case AirHRMessages.Begun:
                    // 断线补发里可能有上一轮 Play 的回执，只认本轮的
                    if (msg.id != PlaySerial) return;
                    Restarts = 0;
                    break;
                case ServerConnection.Disconnected:
                    // 主动断开不会走到这里：服务崩了或口令不对，直接重启（计入重启次数）
                    DisposeConnection();
                    s_Phase = Phase.Idle;
                    EditorApplication.delayCall += () =>
                    {
                        if (s_Phase == Phase.Idle && CanRun()) Restart();
                    };
                    return;
            }
            OnMessage?.Invoke(msg);
        }

        public static void Post(string cmd) => Post(new AirHRCommand { cmd = cmd });

        /// <summary>连上了直接发，否则排队，连上后（sync 之后）按顺序补发。</summary>
        public static void Post(AirHRCommand cmd)
        {
            if (s_Phase == Phase.Connected && SendNow(cmd)) return;
            if (s_Phase == Phase.Failed || !CanRun()) return;
            s_Outbox.Add(cmd);
        }

        /// <summary>丢掉还没发出去的某种命令（退 Play 时没发出去的 begin 不必再发）。</summary>
        public static void DropQueued(string cmd) => s_Outbox.RemoveAll(c => c.cmd == cmd);

        static bool SendNow(AirHRCommand cmd) => s_Conn != null && s_Conn.Send(cmd);

        static void SendExit()
        {
            s_Conn?.SendAndRelease(new AirHRCommand { cmd = AirHRCommands.Exit });
            s_Conn = null;
        }

        static void DisposeConnection()
        {
            s_Conn?.Dispose();
            s_Conn = null;
        }

        /// <summary>域重载前：只断开连接，进程留着，重载后连回来。</summary>
        public static void Disconnect()
        {
            DisposeConnection();
            s_BuildTask = null;
            s_Phase = Phase.Idle;
        }

        /// <summary>Unity 退出或关闭热更：让服务进程退出。</summary>
        public static void Shutdown()
        {
            SendExit();
            s_Outbox.Clear();
            s_Phase = Phase.Idle;
            SessionState.EraseInt(k_Pid);
        }

        /// <summary>重新启用后清掉失败计数，下次 Ensure 重新尝试。</summary>
        public static void ResetFailures()
        {
            Restarts = 0;
            if (s_Phase == Phase.Failed) s_Phase = Phase.Idle;
        }

        /// <summary>重新编译服务端并重启服务。</summary>
        public static void Rebuild()
        {
            s_ForceBuild = true;
            Restarts = 0;
            s_Phase = Phase.Idle;
            Restart();
        }
    }
}
