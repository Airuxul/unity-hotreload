using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime;

namespace Air.HotReload.Server;

/// <summary>
/// 一次 Play：begin 开始收集文件改动并出补丁，end 停止并释放编译。
/// 补丁累计生成：同程序集改过的文件每次都一起编译，补丁只依赖“当前源码 vs baseline”。
/// </summary>
sealed class PlaySession
{
    readonly ProjectModel _project;
    readonly BaselineStore _baseline;
    readonly PatchPipeline _pipeline;
    readonly WarmupScheduler _warmup;
    readonly IMessageSink _sink;
    readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<AssemblyModel, HashSet<string>> _touched = new();

    /// <summary>不在 Play 里时不出补丁：文件改动由 Unity 自己编译，编译完经 sync 进来。</summary>
    volatile bool _active;

    public PlaySession(ProjectModel project, BaselineStore baseline, PatchPipeline pipeline, WarmupScheduler warmup, IMessageSink sink)
    {
        _project = project;
        _baseline = baseline;
        _pipeline = pipeline;
        _warmup = warmup;
        _sink = sink;
    }

    public bool Active => _active;

    /// <summary>文件监听线程里调：Play 中记下改动，等主循环去抖后处理。</summary>
    public bool Enqueue(string path)
    {
        if (!_active || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        path = Path.GetFullPath(path);
        // 补丁源码也是 .cs，输出目录落在监听范围里时别把它当改动
        if (path.StartsWith(_project.OutputDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        _pending[path] = 0;
        return true;
    }

    public bool HasPending => _active && !_pending.IsEmpty;

    public string[] TakePending()
    {
        var files = _pending.Keys.ToArray();
        foreach (var f in files) _pending.TryRemove(f, out _);
        return files;
    }

    /// <summary>
    /// 开始一次 Play：回 begun 之后后台预热。和 baseline 不一致的文件（编译后又改过、关了 Auto Refresh）按改动处理；
    /// 只是保存过、内容没变的会在 Process 里跳过。
    /// </summary>
    public void Begin(int serial, bool warm = true)
    {
        var sw = Stopwatch.StartNew();
        _touched.Clear();
        _pending.Clear();
        var changed = _project.Assemblies.SelectMany(a => _baseline.Changed(a)).ToList();
        _active = true;
        // Unity 收到 begun 之前的补丁一律丢弃：断线补发的可能是上一轮 Play 的
        _sink.Send(new AirHRMessage { type = AirHRMessages.Begun, id = serial, message = $"baseline {_project.Assemblies.Sum(a => _baseline.Count(a))} 个源文件", ms = sw.ElapsedMilliseconds });
        if (warm) _warmup.Request();
        if (changed.Count > 0)
        {
            _sink.Log($"{changed.Count} 个文件和上次编译时不一致（可能改了未编译），按改动处理：" + string.Join(", ", changed.Take(5).Select(Path.GetFileName)));
            foreach (var f in changed) Enqueue(f);
        }
    }

    /// <summary>结束 Play：等预热结束后释放编译和引用，常驻内存压回去。</summary>
    public void End(ReferenceCache refs)
    {
        _active = false;
        _touched.Clear();
        _pending.Clear();
        _warmup.Wait();
        _pipeline.ReleaseAll();
        refs.Clear();
        Compact();
        _sink.Log("退出 Play，已释放编译：" + Memory());
    }

    public static void Compact()
    {
        // Aggressive：压缩后把空闲区域还给系统，否则托管堆只剩几十 MB 时私有提交仍有几百 MB
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
    }

    /// <summary>日志用：工作集 / 私有提交 / 托管堆。</summary>
    public static string Memory()
    {
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        return $"工作集 {p.WorkingSet64 >> 20} MB 私有 {p.PrivateMemorySize64 >> 20} MB 托管 {GC.GetTotalMemory(false) >> 20} MB";
    }

    public void Process(string[] files)
    {
        _warmup.Wait();
        var byAsm = new Dictionary<AssemblyModel, List<string>>();
        var skipped = new Dictionary<AssemblyModel, List<string>>();
        foreach (var file in files)
        {
            var asm = _project.FindOrInferAssembly(file);
            if (asm == null)
            {
                if (File.Exists(file)) _sink.Log($"新文件找不到所属程序集，需要全量编译：{file}");
                continue;
            }
            if (!File.Exists(file)) continue;
            if (!_touched.TryGetValue(asm, out var touched))
            {
                touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _touched[asm] = touched;
            }
            if (!touched.Contains(file) && _baseline.IsSame(asm, file)) continue;

            if (asm.ExcludedFiles.Contains(file) && _pipeline.IsExcludedActive(asm))
            {
                if (!skipped.TryGetValue(asm, out var s)) skipped[asm] = s = new List<string>();
                s.Add(file);
                continue;
            }

            touched.Add(file);
            if (!byAsm.TryGetValue(asm, out var list)) byAsm[asm] = list = new List<string>();
            list.Add(file);
        }

        foreach (var (asm, list) in skipped)
        {
            _sink.Send(new AirHRMessage
            {
                type = AirHRMessages.Skipped,
                assembly = asm.Name,
                files = list.ToArray(),
                notices = list.Select(f => PatchNotice.OfFile(AirHRNoticeKinds.Excluded, f, "排除热更的文件，改动全量编译后生效")).ToArray(),
            });
        }

        foreach (var (asm, changed) in byAsm)
        {
            _sink.Send(new AirHRMessage { type = AirHRMessages.Compiling, assembly = asm.Name, files = changed.ToArray() });
            PatchResult r;
            try
            {
                r = _pipeline.Build(asm, _touched[asm].ToList(), changed);
            }
            catch (Exception e)
            {
                _sink.Send(new AirHRMessage { type = AirHRMessages.Error, assembly = asm.Name, files = changed.ToArray(), errors = new[] { "服务端异常: " + e } });
                continue;
            }

            _sink.Send(new AirHRMessage
            {
                type = r.Ok ? (r.Empty ? AirHRMessages.Empty : AirHRMessages.Patch) : AirHRMessages.Error,
                id = r.Id,
                assembly = asm.Name,
                dll = r.Dll,
                pdb = r.Pdb,
                source = r.SourceDir,
                ms = r.Ms,
                methods = r.Methods,
                newTypes = r.NewTypes,
                types = r.ChangedTypes.Distinct().ToArray(),
                files = changed.ToArray(),
                notices = r.DistinctNotices(),
                errors = r.Errors.ToArray(),
            });
        }
    }
}

/// <summary>后台预热；预热中又来了请求就在这一轮结束后再跑一轮。出补丁前先等它结束。</summary>
sealed class WarmupScheduler
{
    readonly PatchPipeline _pipeline;
    readonly IMessageSink _sink;
    readonly object _lock = new();
    Task _task = Task.CompletedTask;
    int _count;

    public WarmupScheduler(PatchPipeline pipeline, IMessageSink sink)
    {
        _pipeline = pipeline;
        _sink = sink;
    }

    public void Request()
    {
        lock (_lock)
        {
            _task = _task.ContinueWith(_ => Run(), TaskScheduler.Default);
        }
    }

    public void Wait()
    {
        Task t;
        lock (_lock) t = _task;
        t.Wait();
    }

    void Run()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var name = _pipeline.Warmup();
            if (name == null) return;
            _sink.Send(new AirHRMessage
            {
                type = AirHRMessages.Warm,
                id = Interlocked.Increment(ref _count),
                assembly = name,
                ms = sw.ElapsedMilliseconds,
                message = PlaySession.Memory(),
            });
        }
        catch (Exception e)
        {
            _sink.Log("预热失败: " + e);
        }
    }
}

/// <summary>监听源码目录的 .cs 改动。</summary>
sealed class ChangeWatcher
{
    readonly List<FileSystemWatcher> _watchers = new();
    readonly Func<string, bool> _onChange;
    readonly Action _signal;
    readonly IMessageSink _sink;
    List<string> _roots = new();

    public ChangeWatcher(Func<string, bool> onChange, Action signal, IMessageSink sink)
    {
        _onChange = onChange;
        _signal = signal;
        _sink = sink;
    }

    /// <summary>监听目录变了才重建。</summary>
    public void Watch(IEnumerable<string> roots)
    {
        var list = roots.ToList();
        if (list.SequenceEqual(_roots, StringComparer.OrdinalIgnoreCase)) return;
        _roots = list;
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var root in list)
        {
            if (!Directory.Exists(root)) continue;
            var w = new FileSystemWatcher(root, "*.cs")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Changed += (_, e) => On(e.FullPath);
            w.Created += (_, e) => On(e.FullPath);
            w.Renamed += (_, e) => On(e.FullPath);
            w.Error += (_, e) => _sink.Log("文件监听出错: " + e.GetException().Message);
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
        if (_watchers.Count > 0) _sink.Log("监听目录：" + string.Join("; ", _watchers.Select(w => w.Path)));
    }

    void On(string path)
    {
        if (_onChange(path)) _signal();
    }
}
