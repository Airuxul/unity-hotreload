using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 补丁编译里的同名类型（CS0433）。补丁编译里原程序集只是一个 dll 引用，又忽略了访问检查，正常编译不会撞的名字这里会撞：
/// - 原程序集和它的引用里各有一个 public 同名类型（正常编译时源码里的那个胜出）；
/// - 别的程序集里有 internal 的同名类型（ImageSharp 自带的 System.HashCode）。
/// 每个引用都带一个 extern alias；补丁源码里撞名的类型写成 别名::全名（SymbolMap.TypeName），文件开头声明用到的别名。
/// 每个程序集一份，查名缓存跨补丁复用。
/// </summary>
public sealed class TypeConflicts
{
    const string AliasPrefix = "__hr_ref";

    readonly Compilation _patch;
    readonly Dictionary<string, bool> _duplicate = new();
    readonly Dictionary<AssemblyIdentity, string> _aliases = new();
    HashSet<string> _sharedNames;

    /// <param name="patch">只有引用的补丁编译，引用已经过 WithAliases</param>
    public TypeConflicts(Compilation patch)
    {
        _patch = patch;
        foreach (var r in patch.References)
        {
            if (patch.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol a) _aliases.TryAdd(a.Identity, r.Properties.Aliases.First(x => x.StartsWith(AliasPrefix)));
        }
    }

    /// <summary>每个引用加一个 extern alias（保留 global 和已有别名），按下标命名。</summary>
    public static List<MetadataReference> WithAliases(List<MetadataReference> references)
    {
        return references.Select((r, i) =>
        {
            var existing = r.Properties.Aliases.IsEmpty ? new[] { "global" } : r.Properties.Aliases.ToArray();
            return r.WithAliases(existing.Append(AliasPrefix + i));
        }).ToList();
    }

    /// <summary>补丁编译里这个程序集的 extern alias。</summary>
    public string AliasOf(AssemblyIdentity assembly) => _aliases.TryGetValue(assembly, out var alias) ? alias : null;

    /// <summary>文件里用到、开头还没声明的 extern alias 补上。</summary>
    public static CompilationUnitSyntax WithExterns(CompilationUnitSyntax root)
    {
        var declared = root.Externs.Select(e => e.Identifier.ValueText).ToHashSet();
        var missing = root.DescendantNodes().OfType<AliasQualifiedNameSyntax>()
            .Select(a => a.Alias.Identifier.ValueText)
            .Where(a => a.StartsWith(AliasPrefix) && !declared.Contains(a))
            .Distinct()
            .Select(a => SyntaxFactory.ExternAliasDirective(a))
            .ToList();
        return missing.Count == 0 ? root : root.WithExterns(SyntaxFactory.List(missing.Concat(root.Externs)));
    }

    /// <summary>补丁编译的引用里有不止一个这个 metadata 全名的类型。</summary>
    public bool IsDuplicate(string metadataName)
    {
        var simple = metadataName.Substring(metadataName.LastIndexOf('.') + 1);
        var tick = simple.IndexOf('`');
        if (!SharedNames.Contains(tick < 0 ? simple : simple.Substring(0, tick))) return false;
        if (!_duplicate.TryGetValue(metadataName, out var duplicate))
        {
            _duplicate[metadataName] = duplicate = _patch.GetTypesByMetadataName(metadataName).Length > 1;
        }
        return duplicate;
    }

    /// <summary>
    /// 在不止一个引用里出现的类型简单名（不带 `n）。只读元数据里的名字表、不建符号，几乎所有名字到这一步就排除了，
    /// 剩下的才按全名精确查。
    /// </summary>
    HashSet<string> SharedNames
    {
        get
        {
            if (_sharedNames != null) return _sharedNames;
            var seen = new HashSet<string>();
            _sharedNames = new HashSet<string>();
            foreach (var assembly in _patch.References.Select(_patch.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>())
            {
                foreach (var name in assembly.TypeNames.Select(n => n.IndexOf('`') is var t and >= 0 ? n.Substring(0, t) : n).Distinct())
                {
                    if (!seen.Add(name)) _sharedNames.Add(name);
                }
            }
            return _sharedNames;
        }
    }
}
