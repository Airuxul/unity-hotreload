using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Air.HotReload.Server;

/// <summary>
/// 排除配置命中的源文件（如生成的协议代码）编成只有元数据的程序集，缓存在 Library/AirHotReload/Cache/&lt;程序集&gt;/excluded.dll，
/// 内存里的编译只挂这个引用，不放它们的语法树。只在这些文件变了时后台重编，没编好之前照常用骨架。
/// 启用前检查：partial 类型不能跨排除边界、排除的文件要能单独编译（声明不依赖其余源码），不满足就整组不排除。
/// </summary>
sealed class ExcludedAssembly
{
    enum State
    {
        None,
        Building,
        Ready,
        Rejected,
    }

    readonly AssemblyModel _asm;
    readonly IMessageSink _sink;
    readonly ReferenceCache _refs;
    readonly object _lock = new();
    State _state;
    string _key;
    string _reason;
    Task _build;

    public ExcludedAssembly(AssemblyModel asm, IMessageSink sink, ReferenceCache refs)
    {
        _asm = asm;
        _sink = sink;
        _refs = refs;
    }

    string DllPath => Path.Combine(_asm.CacheDir, "excluded.dll");
    string KeyPath => Path.Combine(_asm.CacheDir, "excluded.key");
    /// <summary>元数据程序集名的后缀，SymbolMap 据此认出这部分类型。</summary>
    public const string NameSuffix = ".AirHRExcluded";

    string AssemblyName => _asm.Name + NameSuffix;

    /// <summary>可以挂进编译的元数据引用；没有排除、没编好或检查不过返回 null。</summary>
    public MetadataReference Reference
    {
        get
        {
            lock (_lock) return _state == State.Ready ? _refs.Get(DllPath) : null;
        }
    }

    /// <summary>sync 后调：排除的文件或引用变了就后台重编。返回摘要，没有排除返回 null。</summary>
    public string Update(List<SkeletonEntry> skeletons)
    {
        var files = _asm.ExcludedFiles.Where(File.Exists).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        lock (_lock)
        {
            if (files.Count == 0)
            {
                _state = State.None;
                return null;
            }

            var inside = new HashSet<string>(skeletons.Where(s => _asm.ExcludedFiles.Contains(s.Path)).SelectMany(s => s.Partials));
            var cross = skeletons.Where(s => !_asm.ExcludedFiles.Contains(s.Path)).SelectMany(s => s.Partials.Where(inside.Contains).Select(p => (p, s.Path))).FirstOrDefault();
            if (cross.p != null)
            {
                return Reject($"partial 类型 {cross.p} 在排除范围外也有部分（{Path.GetFileName(cross.Path)}），{files.Count} 个文件照常参与热更");
            }

            var key = Key(files);
            if (key == _key && _state is State.Ready or State.Building or State.Rejected) return Summary(files.Count);
            _key = key;
            if (File.Exists(DllPath) && File.Exists(KeyPath) && File.ReadAllText(KeyPath) == key)
            {
                _state = State.Ready;
                return Summary(files.Count);
            }

            _state = State.Building;
            var references = _asm.References.Where(File.Exists).ToList();
            var parse = _asm.ParseOptions;
            _build = Task.Run(() =>
            {
                Build(files, references, parse, key);
                // 编译占的几百 MB 在 Play 外没有别的时机释放（sync / end 都已经过去了）
                PlaySession.Compact();
            });
            return $"{files.Count} 个排除文件后台编译中";
        }
    }

    string Summary(int count) => _state switch
    {
        State.Ready => $"排除 {count} 个文件",
        State.Rejected => _reason,
        _ => $"{count} 个排除文件后台编译中",
    };

    string Reject(string reason)
    {
        if (_state != State.Rejected || _reason != reason) _sink.Log($"{_asm.Name} 排除配置未生效：{reason}");
        _state = State.Rejected;
        _reason = reason;
        _key = null;
        return reason;
    }

    void Build(List<string> files, List<string> references, CSharpParseOptions parse, string key)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var trees = new SyntaxTree[files.Count];
            Parallel.For(0, files.Count, i => trees[i] = CSharpSyntaxTree.ParseText(SourceText.From(FileStamp.ReadText(files[i]) ?? "", Encoding.UTF8), parse, files[i]));
            // 源码编译的程序集名就是原程序集名，internal 成员要对它可见
            var ivt = CSharpSyntaxTree.ParseText($"[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"{_asm.Name}\")]", parse);
            var compilation = CSharpCompilation.Create(AssemblyName, trees.Append(ivt), references.Select(r => (MetadataReference)MetadataReference.CreateFromFile(r)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: _asm.AllowUnsafe));

            Directory.CreateDirectory(_asm.CacheDir);
            var tmp = DllPath + ".tmp";
            EmitResult emit;
            using (var fs = File.Create(tmp)) emit = compilation.Emit(fs, options: new EmitOptions(metadataOnly: true));
            if (!emit.Success)
            {
                File.Delete(tmp);
                var first = emit.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
                lock (_lock)
                {
                    if (_key == key) Reject($"排除的文件不能单独编译（{first}），照常参与热更");
                }
                return;
            }

            lock (_lock)
            {
                if (_key != key) return;
                File.Move(tmp, DllPath, true);
                File.WriteAllText(KeyPath, key);
                _state = State.Ready;
            }
            _sink.Log($"{_asm.Name} 排除的 {files.Count} 个文件已编成元数据程序集（{sw.ElapsedMilliseconds} ms），下次进 Play 生效");
        }
        catch (Exception e)
        {
            lock (_lock)
            {
                if (_key == key) Reject("编译排除文件失败：" + e.Message);
            }
        }
    }

    /// <summary>排除文件的修改时间 + 大小、宏、引用路径。引用 dll 每次编译都会变，只看路径：元数据按名字引用外部类型，旧的照样能用。</summary>
    string Key(List<string> files)
    {
        var sb = new StringBuilder(_asm.CacheKey).Append('\n');
        foreach (var f in files)
        {
            var s = FileStamp.Of(f);
            sb.Append(f).Append('|').Append(s?.Ticks).Append('|').Append(s?.Length).Append('\n');
        }
        foreach (var r in _asm.References.OrderBy(r => r, StringComparer.OrdinalIgnoreCase)) sb.Append(r).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>调试 / 测试：等后台编译结束。</summary>
    public void WaitBuild(TimeSpan timeout)
    {
        Task build;
        lock (_lock) build = _build;
        build?.Wait(timeout);
    }
}
