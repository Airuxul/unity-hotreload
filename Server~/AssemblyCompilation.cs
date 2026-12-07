using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Air.HotReload.Server;

/// <summary>
/// 一个程序集在一次 Play 里的完整编译：和 Unity 同一份源码、同一组引用，语义分析看到的就是正常编译看到的。
/// 没改到的文件只放骨架；改到的文件（连同它 partial 类型的其他部分）换回完整语法树。
/// 原 dll 以只带别名的引用挂在里面：它的类型不进全局命名空间、不和源码冲突，又和源码符号同属一个编译，可以直接比较。
/// 退出 Play 时整个丢掉。
/// </summary>
sealed class AssemblyCompilation
{
    /// <summary>源码编译里原 dll 的别名，源码里不会用到它。</summary>
    const string OriginalAlias = "__hr_original";

    readonly AssemblyModel _asm;
    readonly SkeletonCache _skeletons;
    readonly Dictionary<string, SyntaxTree> _trees = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已换成完整语法树的文件，及换入时文件的修改时间 + 大小。</summary>
    readonly Dictionary<string, FileStamp> _full = new(StringComparer.OrdinalIgnoreCase);

    public CSharpCompilation Source { get; private set; }
    public MetadataReference OriginalRef { get; }

    /// <summary>原程序集 dll + 引用，每个引用都带一个 extern alias（见 TypeConflicts）。补丁在它上面编译。</summary>
    public List<MetadataReference> PatchReferences { get; }

    public TypeConflicts Conflicts { get; }

    /// <summary>排除的文件以元数据引用挂着（不在语法树里）：改到它们只能提示全量编译。</summary>
    public bool ExcludedActive { get; }

    public AssemblyCompilation(AssemblyModel asm, SkeletonCache skeletons, List<SkeletonEntry> entries, MetadataReference excluded, ReferenceCache refs, string runtimeDll,
        CSharpCompilationOptions patchOptions)
    {
        _asm = asm;
        _skeletons = skeletons;
        ExcludedActive = excluded != null;
        var use = ExcludedActive ? entries.Where(e => !asm.ExcludedFiles.Contains(e.Path)).ToList() : entries;
        var trees = new SyntaxTree[use.Count];
        Parallel.For(0, use.Count, i => trees[i] = CSharpSyntaxTree.ParseText(SourceText.From(use[i].Text, Encoding.UTF8), asm.ParseOptions, use[i].Path));
        for (var i = 0; i < use.Count; i++) _trees[use[i].Path] = trees[i];

        var references = asm.References.Where(File.Exists).Select(refs.Get).ToList();
        var original = refs.Get(asm.OutputPath);
        OriginalRef = original.WithAliases(new[] { OriginalAlias });
        var sourceRefs = references.Append(OriginalRef);
        if (excluded != null) sourceRefs = sourceRefs.Append(excluded);
        Source = CSharpCompilation.Create(asm.Name, trees, sourceRefs, RoslynAccess.CreateSourceOptions(asm.AllowUnsafe));

        var patchReferences = references.Append(original).ToList();
        if (File.Exists(runtimeDll)) patchReferences.Add(refs.Get(runtimeDll));
        PatchReferences = TypeConflicts.WithAliases(patchReferences);
        Conflicts = new TypeConflicts(CSharpCompilation.Create("__hr_patch", Array.Empty<SyntaxTree>(), PatchReferences, patchOptions));
    }

    public IAssemblySymbol Original => Source.GetAssemblyOrModuleSymbol(OriginalRef) as IAssemblySymbol;

    public int TreeCount => _trees.Count;

    /// <summary>
    /// 把文件换成当前内容的完整语法树：没换过或换入后又改了的重新解析，新文件加入，删掉的文件移除（记进 deleted）。
    /// 返回仍存在的文件的树。
    /// </summary>
    public List<SyntaxTree> EnsureFull(IEnumerable<string> files, PatchContext context, List<string> deleted)
    {
        var present = new List<SyntaxTree>();
        foreach (var file in files)
        {
            var stamp = FileStamp.Of(file);
            _trees.TryGetValue(file, out var old);
            if (stamp != null && old != null && _full.TryGetValue(file, out var had) && had == stamp.Value)
            {
                present.Add(old);
                continue;
            }
            var text = stamp == null ? null : FileStamp.ReadText(file);
            if (text == null)
            {
                if (old == null) continue;
                Source = Source.RemoveSyntaxTrees(old);
                _trees.Remove(file);
                _full.Remove(file);
                deleted?.Add(file);
                continue;
            }
            var tree = _skeletons.Parse(_asm, file, text, context);
            Source = old == null ? Source.AddSyntaxTrees(tree) : Source.ReplaceSyntaxTree(old, tree);
            _trees[file] = tree;
            _full[file] = stamp.Value;
            present.Add(tree);
        }
        return present;
    }

    /// <summary>
    /// 树里 partial 类型的其他部分所在的文件，传递闭包（其他部分里的 partial 类型再往外找）。
    /// 构造函数要用到各部分的字段初始值，告警判断要比对各部分的成员，这些文件都得是完整语法树。
    /// </summary>
    public List<SyntaxTree> WithPartialSiblings(List<SyntaxTree> trees, PatchContext context)
    {
        var result = new List<SyntaxTree>(trees);
        var seen = new HashSet<string>(trees.Select(t => t.FilePath), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Count; i++)
        {
            var siblings = PartialSiblings(result[i]).Select(t => t.FilePath).Where(seen.Add).ToList();
            if (siblings.Count == 0) continue;
            // 换进来的只有还没见过的文件，result 里已有的树仍在编译里
            result.AddRange(EnsureFull(siblings, context, null));
        }
        return result;
    }

    IEnumerable<SyntaxTree> PartialSiblings(SyntaxTree tree)
    {
        var model = Source.GetSemanticModel(tree);
        return tree.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
            .OfType<TypeDeclarationSyntax>()
            .Where(t => t.Modifiers.Any(SyntaxKind.PartialKeyword))
            .SelectMany(t => model.GetDeclaredSymbol(t)?.DeclaringSyntaxReferences ?? default)
            .Select(r => r.SyntaxTree)
            .Where(t => t != tree)
            .ToList();
    }
}
