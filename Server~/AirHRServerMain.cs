using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Air.HotReload.Server;

/// <summary>
/// 常驻服务：Unity 打开工程后启动，跨 Play、跨域重载存活，Unity 退出时跟着退出。
/// Unity 每次编译完发 sync（服务增量更新骨架缓存与 baseline），进 Play 发 begin（从缓存建编译、开始出补丁），退 Play 发 end（释放编译）。
/// Play 外只留缓存索引，内存压到最低。
/// </summary>
public static class AirHRServerMain
{
    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: AirHotReload.Server <config.json> [--once <file...> | --bench <次数> [--one] [--warm] <file...>]");
            return 1;
        }

        var debug = args.Length > 2 && args[1] is "--once" or "--bench";
        IMessageSink console = new ConsoleSink();
        AirHRServerConfig config;
        try
        {
            config = ReadConfig(args[0]);
        }
        catch (Exception e)
        {
            console.Send(new AirHRMessage { type = AirHRMessages.Fatal, message = "读取配置失败: " + e.Message });
            return 1;
        }

        var sw = Stopwatch.StartNew();
        Directory.CreateDirectory(config.outputDir);
        if (debug) return new Server(config, console).RunDebug(args, sw);

        // 先开始监听：Unity 等端口文件出现就能连上，之后的进度经连接看得到
        var channel = new TcpChannel(config.token, Path.Combine(config.outputDir, "server.log"));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => channel.Send(new AirHRMessage { type = AirHRMessages.Fatal, message = "热更服务异常退出: " + e.ExceptionObject });
        var server = new Server(config, channel);
        channel.Listen(config.portFile, server.OnCommand);
        // 同步和预热要占满 CPU 几秒，别和 Unity 抢
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception) { }
        return server.Run(sw);
    }

    static AirHRServerConfig ReadConfig(string path)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return AirHRJson.Read<AirHRServerConfig>(File.ReadAllText(path));
            }
            catch (IOException) when (i < 5)
            {
                Thread.Sleep(100);
            }
        }
    }

    sealed class Server
    {
        readonly IMessageSink _sink;
        readonly ProjectModel _project;
        readonly ReferenceCache _refs = new();
        readonly SkeletonCache _skeletons;
        readonly BaselineStore _baseline;
        readonly Dictionary<string, ExcludedAssembly> _excluded = new();
        readonly PatchPipeline _pipeline;
        readonly WarmupScheduler _warmup;
        readonly PlaySession _session;
        readonly ChangeWatcher _watcher;
        readonly ConcurrentQueue<AirHRCommand> _commands = new();
        readonly AutoResetEvent _signal = new(false);

        public Server(AirHRServerConfig config, IMessageSink sink)
        {
            _sink = sink;
            _project = new ProjectModel(config);
            _baseline = new BaselineStore(_project.ProjectRoot);
            var plugins = RewriterPlugins.Load(config.rewriterPlugins, sink.Log);
            _skeletons = new SkeletonCache(plugins);
            _pipeline = new PatchPipeline(_project, plugins, _skeletons, _baseline, _refs, Excluded);
            _warmup = new WarmupScheduler(_pipeline, sink);
            _session = new PlaySession(_project, _baseline, _pipeline, _warmup, sink);
            _watcher = new ChangeWatcher(_session.Enqueue, () => _signal.Set(), sink);
            TreeEmitter.AddUnityMessages(config.unityMessages);
        }

        ExcludedAssembly Excluded(AssemblyModel asm)
        {
            lock (_excluded)
            {
                if (!_excluded.TryGetValue(asm.Name, out var e)) _excluded[asm.Name] = e = new ExcludedAssembly(asm, _sink, _refs);
                return e;
            }
        }

        public int Run(Stopwatch sw)
        {
            StartParentWatch(_project.Config.parentPid);
            _sink.Send(new AirHRMessage { type = AirHRMessages.Ready, message = $"{_project.Assemblies.Count} 个程序集", ms = sw.ElapsedMilliseconds });
            Sync(null);

            // 退出走 Environment.Exit：父进程结束或收到 exit 命令
            while (true)
            {
                _signal.WaitOne(500);
                while (_commands.TryDequeue(out var cmd)) Handle(cmd);
                if (!_session.HasPending) continue;

                // 去抖：编辑器保存可能连发多次事件
                Thread.Sleep(120);
                _session.Process(_session.TakePending());
            }
        }

        /// <summary>
        /// 调试：--once &lt;file...&gt; 对指定文件出一次补丁后退出；--bench 见 Bench。
        /// 先按配置同步缓存（排除文件的元数据程序集等它编完），再开始一次不预热的 Play。
        /// </summary>
        public int RunDebug(string[] args, Stopwatch sw)
        {
            Sync(null);
            lock (_excluded)
            {
                foreach (var e in _excluded.Values) e.WaitBuild(TimeSpan.FromMinutes(2));
            }
            var startup = sw.ElapsedMilliseconds;
            _session.Begin(0, warm: false);
            _session.TakePending();

            if (args[1] == "--once")
            {
                _session.Process(args.Skip(2).Select(Path.GetFullPath).ToArray());
                return 0;
            }
            return Bench.Run(_project, _baseline, _pipeline, args.Skip(2).ToArray(), startup);
        }

        /// <summary>连接线程里调：命令交给主循环执行，和出补丁串行。</summary>
        public void OnCommand(AirHRCommand cmd)
        {
            if (cmd.cmd == AirHRCommands.Exit) Environment.Exit(0);
            _commands.Enqueue(cmd);
            _signal.Set();
        }

        void Handle(AirHRCommand cmd)
        {
            switch (cmd.cmd)
            {
                case AirHRCommands.Sync:
                    AirHRServerConfig config;
                    try
                    {
                        config = ReadConfig(cmd.config);
                    }
                    catch (Exception e)
                    {
                        _sink.Log("读取同步配置失败，沿用上一份: " + e.Message);
                        return;
                    }
                    Sync(config);
                    break;
                case AirHRCommands.Begin:
                    _session.Begin(cmd.serial);
                    break;
                case AirHRCommands.End:
                    _session.End(_refs);
                    break;
            }
        }

        /// <summary>对齐 Unity 编译结果：换程序集清单，增量更新骨架缓存、baseline、排除文件的元数据程序集。config 为 null 表示用当前配置（启动时）。</summary>
        void Sync(AirHRServerConfig config)
        {
            var sw = Stopwatch.StartNew();
            var parts = new List<string>();
            try
            {
                _warmup.Wait();
                if (config != null)
                {
                    _project.Reload(config);
                    TreeEmitter.AddUnityMessages(config.unityMessages);
                }
                _pipeline.ReleaseAll();
                foreach (var asm in _project.Assemblies)
                {
                    if (!File.Exists(Path.Combine(asm.CacheDir, "skeleton.bin"))) _sink.Log($"{asm.Name} 首次建立缓存（{asm.SourceFiles.Length} 个文件）…");
                    var (entries, regenerated) = _skeletons.Refresh(asm);
                    var changed = _baseline.Update(asm);
                    var excluded = Excluded(asm).Update(entries);
                    if (regenerated + changed > 0 || excluded != null)
                    {
                        parts.Add($"{asm.Name} 骨架 {regenerated} baseline {changed}" + (excluded == null ? "" : "，" + excluded));
                    }
                }
            }
            catch (Exception e)
            {
                _sink.Log("同步失败: " + e);
                return;
            }
            _watcher.Watch(_project.RootsToWatch());
            if (!_session.Active) _refs.Clear();
            PlaySession.Compact();
            _sink.Send(new AirHRMessage
            {
                type = AirHRMessages.Synced,
                ms = sw.ElapsedMilliseconds,
                message = (parts.Count == 0 ? "无变化" : string.Join("；", parts)) + "，" + PlaySession.Memory(),
            });
        }

        static void StartParentWatch(int pid)
        {
            if (pid <= 0) return;
            new Thread(() =>
            {
                try
                {
                    using var parent = Process.GetProcessById(pid);
                    parent.WaitForExit();
                }
                catch (ArgumentException)
                {
                }
                Environment.Exit(0);
            }) { IsBackground = true, Name = "parent-watch" }.Start();
        }
    }
}
