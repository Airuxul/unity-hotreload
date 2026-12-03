using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Air.HotReload.Server;

public static class Program
{
    static Workspace s_Ws;
    static PatchBuilder s_Builder;
    static readonly ConcurrentDictionary<string, byte> s_Pending = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<AssemblyModel, HashSet<string>> s_Touched = new();
    static readonly AutoResetEvent s_Signal = new(false);
    static readonly List<FileSystemWatcher> s_Watchers = new();
    static volatile bool s_Exit;
    static bool s_Paused;

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: AirHotReload.Server <config.json>");
            return 1;
        }

        ServerConfig config;
        try
        {
            config = Wire.Read<ServerConfig>(File.ReadAllText(args[0]));
        }
        catch (Exception e)
        {
            Wire.Send(new ServerMessage { type = "fatal", message = "读取配置失败: " + e.Message });
            return 1;
        }

        var sw = Stopwatch.StartNew();
        s_Ws = new Workspace(config);
        var stale = s_Ws.SnapshotBaseline();
        Directory.CreateDirectory(config.outputDir);
        s_Builder = new PatchBuilder(s_Ws, RewriterPlugins.Load(config.rewriterPlugins), config.outputDir, config.sessionId);

        // 调试：AirHotReload.Server <config.json> --once <file...>，对指定文件出一次补丁后退出
        if (args.Length > 2 && args[1] == "--once")
        {
            Process(args.Skip(2).Select(Path.GetFullPath).ToArray());
            return 0;
        }

        StartParentWatch(config.parentPid);
        StartStdinLoop();
        StartWatchers();
        Wire.Send(new ServerMessage
        {
            type = "ready",
            message = $"{s_Ws.Assemblies.Count} 个程序集，{s_Ws.BaselineCount} 个源文件",
            ms = sw.ElapsedMilliseconds,
        });

        if (stale.Count > 0)
        {
            Wire.Log($"{stale.Count} 个文件比编译产物新（可能改了未编译），按改动处理：" + string.Join(", ", stale.Take(5).Select(Path.GetFileName)));
            foreach (var f in stale) Enqueue(f);
        }

        // 预热 Roslyn：首个补丁不用再付 JIT 与元数据加载的时间
        ThreadPool.QueueUserWorkItem(_ => Warmup());

        while (!s_Exit)
        {
            s_Signal.WaitOne(500);
            if (s_Pending.IsEmpty || s_Paused) continue;

            // 去抖：编辑器保存可能连发多次事件
            Thread.Sleep(120);
            var files = s_Pending.Keys.ToArray();
            foreach (var f in files) s_Pending.TryRemove(f, out _);
            Process(files);
        }
        return 0;
    }

    static void Warmup()
    {
        try
        {
            var asm = s_Ws.Assemblies.OrderByDescending(a => a.SourceFiles.Length).FirstOrDefault();
            if (asm == null) return;
            var refs = asm.References.Where(File.Exists).Select(s_Ws.GetReference).Append(s_Ws.GetReference(asm.OutputPath)).ToList();
            var tree = CSharpSyntaxTree.ParseText("class __Warmup { int M() { return 1; } }", asm.ParseOptions);
            var comp = CSharpCompilation.Create("__warmup", new[] { tree }, refs, RoslynAccess.CreateOptions(false));
            using var ms = new MemoryStream();
            comp.Emit(ms);
        }
        catch (Exception e)
        {
            Wire.Log("预热失败: " + e.Message);
        }
    }

    static void Process(string[] files)
    {
        var byAsm = new Dictionary<AssemblyModel, List<string>>();
        foreach (var file in files)
        {
            var asm = s_Ws.FindAssembly(file);
            if (asm == null)
            {
                if (File.Exists(file)) Wire.Log($"新文件不在任何程序集里，需要全量编译：{file}");
                continue;
            }
            if (!s_Touched.TryGetValue(asm, out var touched))
            {
                touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                s_Touched[asm] = touched;
            }

            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }
            if (!touched.Contains(file) && s_Ws.GetBaseline(file) != null && s_Ws.IsSameAsBaseline(file, text)) continue;

            touched.Add(file);
            if (!byAsm.TryGetValue(asm, out var list)) byAsm[asm] = list = new List<string>();
            list.Add(file);
        }

        foreach (var (asm, changed) in byAsm)
        {
            Wire.Send(new ServerMessage { type = "compiling", assembly = asm.Name, files = changed.ToArray() });
            PatchResult r;
            try
            {
                // 累计：同程序集改过的文件每次都一起编译，补丁只依赖“当前源码 vs baseline”
                r = s_Builder.Build(asm, s_Touched[asm].ToList());
            }
            catch (Exception e)
            {
                Wire.Send(new ServerMessage { type = "error", assembly = asm.Name, files = changed.ToArray(), errors = new[] { "服务端异常: " + e } });
                continue;
            }

            Wire.Send(new ServerMessage
            {
                type = r.Ok ? (r.Empty ? "empty" : "patch") : "error",
                id = r.Id,
                assembly = asm.Name,
                dll = r.Dll,
                pdb = r.Pdb,
                source = r.SourceDir,
                ms = r.Ms,
                methods = r.Methods,
                files = changed.ToArray(),
                warnings = r.Warnings.Distinct().ToArray(),
                errors = r.Errors.ToArray(),
            });
        }
    }

    static void StartWatchers()
    {
        foreach (var root in s_Ws.RootsToWatch())
        {
            if (!Directory.Exists(root)) continue;
            var w = new FileSystemWatcher(root, "*.cs")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Changed += (_, e) => Enqueue(e.FullPath);
            w.Created += (_, e) => Enqueue(e.FullPath);
            w.Renamed += (_, e) => Enqueue(e.FullPath);
            w.Error += (_, e) => Wire.Log("文件监听出错: " + e.GetException().Message);
            w.EnableRaisingEvents = true;
            s_Watchers.Add(w);
        }
        if (s_Watchers.Count > 0) Wire.Log("监听目录：" + string.Join("; ", s_Watchers.Select(w => w.Path)));
    }

    static void Enqueue(string path)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return;
        s_Pending[Path.GetFullPath(path)] = 0;
        s_Signal.Set();
    }

    static void StartParentWatch(int pid)
    {
        if (pid <= 0) return;
        var thread = new Thread(() =>
        {
            try
            {
                using var parent = System.Diagnostics.Process.GetProcessById(pid);
                parent.WaitForExit();
            }
            catch (ArgumentException)
            {
            }
            Environment.Exit(0);
        }) { IsBackground = true, Name = "parent-watch" };
        thread.Start();
    }

    static void StartStdinLoop()
    {
        var thread = new Thread(() =>
        {
            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                ClientCommand cmd;
                try { cmd = Wire.Read<ClientCommand>(line); }
                catch { continue; }
                switch (cmd?.cmd)
                {
                    case "exit":
                        Environment.Exit(0);
                        break;
                    case "pause":
                        s_Paused = true;
                        break;
                    case "resume":
                        s_Paused = false;
                        s_Signal.Set();
                        break;
                }
            }
            // stdin 关闭 = Unity 侧进程对象已释放（例如域重载）
            Environment.Exit(0);
        }) { IsBackground = true, Name = "stdin" };
        thread.Start();
    }
}
