using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Air.HotReload.Server;

static class PatchNotice
{
    /// <summary>某处改动热更不了。</summary>
    public static AirHRNotice At(SyntaxNode node, string message)
    {
        var line = node.GetLocation().GetLineSpan();
        return new AirHRNotice { kind = AirHRNoticeKinds.NeedsRecompile, file = Path.GetFileName(line.Path), line = line.StartLinePosition.Line + 1, message = message };
    }

    public static AirHRNotice OfFile(string kind, string path, string message) => new() { kind = kind, file = Path.GetFileName(path), message = message };
}

sealed class PatchResult
{
    public int Id;
    public bool Ok;
    public bool Empty;
    public string Dll;
    public string Pdb;
    public string SourceDir;
    public int Methods;
    public int NewTypes;
    public long Ms;
    public List<string> Files = new();
    public List<AirHRNotice> Notices = new();
    public List<string> Errors = new();

    /// <summary>本轮触发的文件里声明的类型（反射全名，嵌套用 +），给 Unity 侧判断要刷新什么。</summary>
    public List<string> ChangedTypes = new();

    /// <summary>分段耗时，详细日志与 --bench 用。</summary>
    public string Timings = "";

    /// <summary>去重后的告警（同一处可能被多个成员各报一次）。</summary>
    public AirHRNotice[] DistinctNotices() => Notices.GroupBy(n => n.ToString()).Select(g => g.First()).ToArray();
}

sealed class Laps
{
    readonly Stopwatch _sw = Stopwatch.StartNew();
    readonly StringBuilder _sb = new();
    long _last;

    public void Mark(string name)
    {
        var now = _sw.ElapsedMilliseconds;
        _sb.Append(name).Append(' ').Append(now - _last).Append("ms  ");
        _last = now;
    }

    public override string ToString() => _sb.ToString().TrimEnd();
}

/// <summary>
/// 出补丁：改过的文件换回完整语法树 → 逐文件生成补丁源码 → 改写插件 → 写盘 → 编译补丁程序集。
/// 每个程序集的完整编译在第一次用到（或预热）时从骨架缓存建立，退出 Play 时释放。
/// </summary>
sealed class PatchPipeline
{
    readonly ProjectModel _project;
    readonly List<IPatchRewriter> _plugins;
    readonly SkeletonCache _skeletons;
    readonly BaselineStore _baseline;
    readonly ReferenceCache _refs;
    readonly Func<AssemblyModel, ExcludedAssembly> _excluded;
    readonly Dictionary<AssemblyModel, AssemblyCompilation> _compilations = new();
    readonly CSharpCompilationOptions _patchOptions = RoslynAccess.CreatePatchOptions();
    readonly object _lock = new();
    int _nextId;

    public PatchPipeline(ProjectModel project, List<IPatchRewriter> plugins, SkeletonCache skeletons, BaselineStore baseline, ReferenceCache refs,
        Func<AssemblyModel, ExcludedAssembly> excluded)
    {
        _project = project;
        _plugins = plugins;
        _skeletons = skeletons;
        _baseline = baseline;
        _refs = refs;
        _excluded = excluded;
    }

    AssemblyCompilation Compilation(AssemblyModel asm)
    {
        if (_compilations.TryGetValue(asm, out var c)) return c;
        var (entries, _) = _skeletons.Refresh(asm);
        c = new AssemblyCompilation(asm, _skeletons, entries, _excluded(asm)?.Reference, _refs, _project.RuntimeDll, _patchOptions);
        _compilations[asm] = c;
        return c;
    }

    /// <summary>这个程序集的排除文件不在编译里（改到它们只能全量编译）。</summary>
    public bool IsExcludedActive(AssemblyModel asm)
    {
        lock (_lock) return Compilation(asm).ExcludedActive;
    }

    /// <summary>退出 Play / 清单变了：丢掉全部编译，下次用到时从缓存重建。</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            _compilations.Clear();
            _baseline.ReleaseKeys();
        }
    }

    /// <param name="touchedFiles">本 session 里这个程序集改过的全部文件（累计）</param>
    /// <param name="changedFiles">本轮触发的文件，只用来算 ChangedTypes；null 表示全部</param>
    public PatchResult Build(AssemblyModel asm, IReadOnlyCollection<string> touchedFiles, IReadOnlyCollection<string> changedFiles = null)
    {
        lock (_lock)
        {
            return BuildCore(asm, touchedFiles, changedFiles, warmup: false);
        }
    }

    /// <summary>
    /// 进 Play 后在后台建好最大程序集的编译，再对一个中等大小的真实文件完整走一遍出补丁（全部成员当作改动，不落盘）：
    /// 解析、声明绑定、改写器与 emit 的 JIT 都提前做掉，首个补丁不再付这部分时间。返回预热的程序集名，没有可预热的返回 null。
    /// </summary>
    public string Warmup()
    {
        lock (_lock)
        {
            var asm = _project.Assemblies.OrderByDescending(a => a.SourceFiles.Length).FirstOrDefault();
            var file = asm?.SourceFiles.Where(f => !asm.ExcludedFiles.Contains(f) && File.Exists(f)).OrderBy(f => Math.Abs(new FileInfo(f).Length - 16 * 1024)).FirstOrDefault();
            if (file == null) return null;
            BuildCore(asm, new[] { file }, null, warmup: true);
            return asm.Name;
        }
    }

    static readonly IReadOnlyDictionary<string, SyntaxNode> s_EmptyBaseline = new Dictionary<string, SyntaxNode>();

    /// <param name="warmup">预热：不占补丁编号、不对比 baseline、补丁源码和 dll 只出到内存</param>
    PatchResult BuildCore(AssemblyModel asm, IReadOnlyCollection<string> touchedFiles, IReadOnlyCollection<string> changedFiles, bool warmup)
    {
        var sw = Stopwatch.StartNew();
        var result = new PatchResult { Id = warmup ? 0 : ++_nextId };
        var laps = new Laps();
        var context = new PatchContext { AssemblyName = asm.Name, PatchId = result.Id, Files = result.Files };

        var compilation = Compilation(asm);
        if (compilation.Original is not { } original)
        {
            result.Errors.Add("原程序集加载失败：" + asm.OutputPath);
            return Finish(result, sw);
        }
        laps.Mark("load");

        // 1. 改过的文件换回完整语法树；要生成的还有它们 partial 类型的其他部分
        var deleted = new List<string>();
        var touched = compilation.EnsureFull(touchedFiles, context, deleted);
        foreach (var f in deleted) result.Notices.Add(PatchNotice.OfFile(AirHRNoticeKinds.NeedsRecompile, f, "文件已删除，其中的类型保持原实现"));
        var trees = compilation.WithPartialSiblings(touched, context);
        result.Files.AddRange(trees.Select(t => t.FilePath));

        var changed = changedFiles == null ? null : new HashSet<string>(changedFiles, StringComparer.OrdinalIgnoreCase);
        foreach (var t in touched)
        {
            if (changed == null || changed.Contains(t.FilePath)) result.ChangedTypes.AddRange(SyntaxPrep.DeclaredTypeNames(t.GetRoot()));
        }
        laps.Mark("parse");

        // 2. 逐文件生成补丁源码（语义在这里按需绑定），最后加上调用桩 / 分发函数所在的支持类
        var source = compilation.Source;
        var map = new SymbolMap(original, compilation.Conflicts, _project.Assemblies.Select(a => a.Name).ToHashSet());
        var patchDir = warmup ? null : Path.Combine(_project.OutputDir, $"patch_{result.Id}");
        if (patchDir != null) Directory.CreateDirectory(patchDir);
        result.SourceDir = patchDir;
        var roots = new List<(string name, CompilationUnitSyntax root)>();
        var sourceTexts = trees.GroupBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var primaryDone = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var support = new SupportClass(map);
        Func<string, IReadOnlyDictionary<string, SyntaxNode>> baselineOf = warmup ? _ => s_EmptyBaseline : file => _baseline.Keys(asm, file, asm.ParseOptions);

        foreach (var tree in trees)
        {
            var emitter = new TreeEmitter(source.GetSemanticModel(tree), map, support, baselineOf, result.Notices, primaryDone);
            var root = emitter.Emit((CompilationUnitSyntax)tree.GetRoot());
            result.Methods += emitter.PatchedMethods;
            result.NewTypes += emitter.NewTypes;
            if (root == null) continue;

            foreach (var p in _plugins) root = p.PostProcess(context, root) ?? root;
            roots.Add((Path.GetFileNameWithoutExtension(tree.FilePath), root));
        }
        if (!support.IsEmpty) roots.Add(("__HR_Support", support.Emit()));
        result.Notices.AddRange(context.Warnings.Select(w => new AirHRNotice { kind = AirHRNoticeKinds.Plugin, message = w }));

        var patchTrees = new List<SyntaxTree>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, root) in roots)
        {
            var unique = name;
            for (var i = 2; !usedNames.Add(unique); i++) unique = name + "_" + i;
            var path = Path.Combine(patchDir ?? "", unique + ".cs");
            // 成员拆出来以后 #if / #endif 不再配对，去掉（失效代码解析时已按宏排除）；用到的 extern alias 在文件开头声明
            // 再按改写时的位置标注插 #line，补丁的序列点指回原文件（断点调试）
            var text = LineDirectives.Apply(TypeConflicts.WithExterns((CompilationUnitSyntax)SyntaxPrep.StripDirectives(root)).NormalizeWhitespace(),
                file => sourceTexts.TryGetValue(file, out var t) ? t.GetText() : null);
            if (patchDir != null) File.WriteAllText(path, text, Encoding.UTF8);
            patchTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), asm.ParseOptions, path));
        }
        laps.Mark("rewrite");

        if (patchTrees.Count == 0)
        {
            result.Ok = true;
            result.Empty = true;
        }
        else
        {
            // 3. 编译补丁程序集；编不过时先看是不是源码本身有错（改到一半），是的话报源码的错
            Compile(asm, compilation, patchTrees, patchDir, result);
            if (!result.Ok) ReportSourceErrors(source, touched, result);
            laps.Mark("emit");
        }
        result.Timings = laps.ToString();
        return Finish(result, sw);
    }

    static void ReportSourceErrors(CSharpCompilation source, List<SyntaxTree> touched, PatchResult result)
    {
        var errors = touched.SelectMany(t => source.GetSemanticModel(t).GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error).Take(20).ToList();
        if (errors.Count == 0) return;
        result.Errors.Clear();
        result.Errors.Add("源码本身有编译错误（Unity 编译也过不了），改好后自动重试：");
        result.Errors.AddRange(errors.Select(Format));
    }

    /// <param name="patchDir">null：dll 和 pdb 只出到内存（预热）</param>
    void Compile(AssemblyModel asm, AssemblyCompilation compilation, List<SyntaxTree> patchTrees, string patchDir, PatchResult result)
    {
        var asmName = $"AirHR.{asm.Name}.{_project.SessionId}.{result.Id}";
        var patch = CSharpCompilation.Create(asmName, patchTrees, compilation.PatchReferences, _patchOptions);
        var dll = patchDir == null ? null : Path.Combine(patchDir, asmName + ".dll");
        var pdb = patchDir == null ? null : Path.Combine(patchDir, asmName + ".pdb");
        using (var peStream = dll == null ? new MemoryStream() : (Stream)File.Create(dll))
        using (var pdbStream = pdb == null ? new MemoryStream() : (Stream)File.Create(pdb))
        {
            var emit = patch.Emit(peStream, pdbStream, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: pdb));
            result.Ok = emit.Success;
            var diagnostics = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (!result.Ok && diagnostics.Count == 0) diagnostics = emit.Diagnostics.ToList();
            result.Errors.AddRange(diagnostics.Take(20).Select(Format));
            if (!result.Ok && result.Errors.Count == 0) result.Errors.Add("Roslyn 未给出诊断信息");
        }
        if (result.Ok)
        {
            result.Dll = dll;
            result.Pdb = pdb;
        }
    }

    static string Format(Diagnostic d)
    {
        var span = d.Location.GetLineSpan();
        var where = span.Path == null ? "" : $"{Path.GetFileName(span.Path)}({span.StartLinePosition.Line + 1}): ";
        return $"{where}{d.Severity} {d.Id} {d.GetMessage()}";
    }

    static PatchResult Finish(PatchResult r, Stopwatch sw)
    {
        r.Ms = sw.ElapsedMilliseconds;
        return r;
    }
}
