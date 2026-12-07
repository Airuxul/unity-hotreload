using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Air.HotReload.Server;

/// <summary>
/// 源码符号 ↔ 原 dll 符号的对应，以及补丁源码里怎么写类型名。
/// 两边同属当前源码的完整编译（原 dll 以只带别名的引用挂在里面），可以直接比较、做类型转换判断。
/// </summary>
public sealed class SymbolMap
{
    readonly IAssemblySymbol _original;
    readonly IReadOnlySet<string> _projectAssemblies;
    readonly Dictionary<ISymbol, ISymbol> _memberCache = new(SymbolEqualityComparer.Default);
    readonly Dictionary<ISymbol, INamedTypeSymbol> _typeCache = new(SymbolEqualityComparer.Default);
    readonly TypeConflicts _conflicts;

    /// <param name="original">原 dll</param>
    /// <param name="conflicts">补丁编译里撞名类型的查询，TypeName 据此决定要不要写 extern alias</param>
    /// <param name="projectAssemblies">参与热更的程序集名：新增 override 只能覆盖这些程序集里的方法</param>
    public SymbolMap(IAssemblySymbol original, TypeConflicts conflicts, IReadOnlySet<string> projectAssemblies)
    {
        _original = original;
        _conflicts = conflicts;
        _projectAssemblies = projectAssemblies;
    }

    /// <summary>本程序集源码里声明的类型。</summary>
    public static bool IsSource(ITypeSymbol type)
    {
        return type is INamedTypeSymbol nt && nt.OriginalDefinition.Locations.Any(l => l.IsInSource);
    }

    public static bool IsSourceMember(ISymbol member) => member?.ContainingType != null && IsSource(member.ContainingType);

    /// <summary>签名比较用的类型全名，源码和原 dll 里的同一个类型得到同一个字符串。</summary>
    public static string OriginalName(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    public INamedTypeSymbol OriginalType(INamedTypeSymbol source)
    {
        source = source.OriginalDefinition;
        if (_typeCache.TryGetValue(source, out var cached)) return cached;

        INamedTypeSymbol result;
        if (source.ContainingType != null)
        {
            result = OriginalType(source.ContainingType)?.GetTypeMembers(source.Name, source.Arity).FirstOrDefault();
        }
        else
        {
            var ns = source.ContainingNamespace?.IsGlobalNamespace == false ? source.ContainingNamespace.ToDisplayString() + "." : "";
            result = _original.GetTypeByMetadataName(ns + source.MetadataName);
        }
        _typeCache[source] = result;
        return result;
    }

    /// <summary>源码成员在原 dll 里的对应成员；签名（含返回类型）不一致视为不存在。</summary>
    public ISymbol OriginalMember(ISymbol source)
    {
        if (source == null) return null;
        source = source.OriginalDefinition;
        if (_memberCache.TryGetValue(source, out var cached)) return cached;

        ISymbol result = null;
        if (source is IMethodSymbol { AssociatedSymbol: { } assoc } accessor and { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove })
        {
            var origAssoc = OriginalMember(assoc);
            result = (origAssoc, accessor.MethodKind) switch
            {
                (IPropertySymbol p, MethodKind.PropertyGet) => p.GetMethod,
                (IPropertySymbol p, MethodKind.PropertySet) => p.SetMethod,
                (IEventSymbol e, MethodKind.EventAdd) => e.AddMethod,
                (IEventSymbol e, MethodKind.EventRemove) => e.RemoveMethod,
                _ => null,
            };
        }
        else
        {
            var type = source.ContainingType == null ? null : OriginalType(source.ContainingType);
            if (type != null)
            {
                var sig = Signature(source);
                result = type.GetMembers(source.Name).FirstOrDefault(m => m.Kind == source.Kind && Signature(m) == sig);
            }
        }
        _memberCache[source] = result;
        return result;
    }

    /// <summary>原 dll 里没有的类型（及其嵌套类型）：整个声明编进补丁程序集。</summary>
    public bool IsPatchLocal(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.ContainingType)
        {
            if (IsSource(t) && OriginalType(t) == null) return true;
        }
        return false;
    }

    /// <summary>补丁代码访问这个成员的方式，规则见 MemberAccess 各值的说明。</summary>
    public MemberAccess Classify(ISymbol member)
    {
        if (member is IMethodSymbol { ReducedFrom: { } extension }) member = extension;
        // 局部函数 / lambda 的 ContainingType 也是所在类型，但它们不是类型成员
        if (member is IMethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction }) return MemberAccess.External;
        if (!IsSourceMember(member)) return MemberAccess.External;
        if (IsPatchLocal(member.ContainingType)) return MemberAccess.Local;
        if (OriginalMember(member) != null) return MemberAccess.Original;
        if (member is IFieldSymbol { IsConst: true }) return MemberAccess.Const;
        if (UnsupportedReason(member) != null) return MemberAccess.Unsupported;
        return member switch
        {
            IFieldSymbol or IEventSymbol => MemberAccess.Stored,
            IPropertySymbol p when MemberShape.IsAutoProperty(p) => MemberAccess.Stored,
            { IsOverride: true } => MemberAccess.Override,
            IPropertySymbol => MemberAccess.Accessor,
            _ => MemberAccess.Method,
        };
    }

    /// <summary>原有类型上的新增成员为什么不能热更；能热更返回 null。</summary>
    public string UnsupportedReason(ISymbol member)
    {
        for (var t = member.ContainingType; t != null; t = t.ContainingType)
        {
            if (t.IsGenericType) return "泛型类型里暂不支持新增成员";
        }
        if (member.ContainingType.IsValueType && !member.IsStatic) return "struct 暂不支持新增实例成员";
        if (member.IsOverride) return OverrideUnsupportedReason(member);
        return member switch
        {
            IFieldSymbol => null,
            IEventSymbol e => MemberShape.IsFieldLike(e) ? null : "自定义 add / remove 的事件暂不支持，改成字段式 event 即可",
            IPropertySymbol { IsIndexer: true } => "暂不支持，可以先写成方法",
            IPropertySymbol => null,
            IMethodSymbol { MethodKind: not MethodKind.Ordinary } => "构造函数 / 运算符 / 析构函数暂不支持",
            IMethodSymbol { ExplicitInterfaceImplementations.Length: > 0 } => "显式接口实现暂不支持",
            IMethodSymbol => null,
            _ => "暂不支持",
        };
    }

    string OverrideUnsupportedReason(ISymbol member)
    {
        switch (member)
        {
            case IMethodSymbol { IsGenericMethod: true }:
                return "泛型方法的 override 暂不支持";
            case IMethodSymbol m:
                return OverriddenUnsupportedReason(m.OverriddenMethod);
            case IPropertySymbol { IsIndexer: true }:
                return "索引器的 override 暂不支持";
            case IPropertySymbol p when MemberShape.IsAutoProperty(p):
                return "自动属性的 override 暂不支持，改成带方法体的属性即可";
            case IPropertySymbol p:
                return Accessors(p).Select(a => a.OverriddenMethod == null ? "override 属性新增了基类没有的访问器" : OverriddenUnsupportedReason(a.OverriddenMethod)).FirstOrDefault(r => r != null);
            default:
                return "事件的 override 暂不支持";
        }
    }

    // 分发函数装在被覆盖方法的入口上：object.ToString 这类引用程序集里的方法调用太频繁，不碰。
    // 被覆盖的方法本身也是这次新增的（原 dll 里没有入口）同样不行
    string OverriddenUnsupportedReason(IMethodSymbol overridden)
    {
        if (overridden == null || overridden.IsAbstract) return "覆盖的是抽象成员";
        if (!_projectAssemblies.Contains(overridden.ContainingAssembly.Name)) return $"覆盖的 {overridden.ContainingType.Name}.{overridden.Name} 不在工程源码里（{overridden.ContainingAssembly.Name}）";
        if (IsSourceMember(overridden) && OriginalMember(overridden) == null) return $"覆盖的 {overridden.ContainingType.Name}.{overridden.Name} 也是新增的";
        return null;
    }

    /// <summary>属性的 get / set（有哪个算哪个）。</summary>
    public static IEnumerable<IMethodSymbol> Accessors(IPropertySymbol p)
    {
        if (p.GetMethod != null) yield return p.GetMethod;
        if (p.SetMethod != null) yield return p.SetMethod;
    }

    /// <summary>字段 / 属性 / 事件的值类型。</summary>
    public static ITypeSymbol ValueType(ISymbol member) => member switch
    {
        IFieldSymbol f => f.Type,
        IPropertySymbol p => p.Type,
        IEventSymbol e => e.Type,
        _ => throw new ArgumentException(member.ToString()),
    };

    public static string KindName(ISymbol s) => s switch
    {
        IFieldSymbol { IsConst: true } => "常量",
        IFieldSymbol => "字段",
        IPropertySymbol { IsIndexer: true } => "索引器",
        IPropertySymbol => "属性",
        IEventSymbol => "事件",
        IMethodSymbol => "方法",
        _ => "成员",
    };

    /// <summary>
    /// 补丁类：原有类型 X 的改动和新增成员放在 X__HR 里（嵌套类型照原样嵌在里面），新增类型就是它自己。
    /// </summary>
    public string PatchClass(INamedTypeSymbol type)
    {
        if (IsPatchLocal(type)) return TypeName(type);
        var chain = new List<string>();
        for (var t = type; t != null; t = t.ContainingType) chain.Insert(0, t.ContainingType == null ? t.Name + PatchNames.Suffix : t.Name);
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() + "." : "";
        return "global::" + ns + string.Join(".", chain);
    }

    /// <summary>
    /// 补丁源码里引用类型用的全名：原有类型就是原 dll 里的那个；嵌在原有类型里的新增类型编在补丁类 X__HR 里，
    /// 顶层那一段写成 X__HR。和别的引用撞名的类型用 extern alias 代替 global::。
    /// </summary>
    public string TypeName(ITypeSymbol type)
    {
        var parts = type.ToDisplayParts(SymbolDisplayFormat.FullyQualifiedFormat);
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var text = parts[i].ToString();
            if (text == "global" && i + 1 < parts.Length && parts[i + 1].ToString() == "::")
            {
                // global::Ns.Type 里第一个类型段决定用哪个别名
                var first = parts.Skip(i + 2).Select(p => p.Symbol).OfType<INamedTypeSymbol>().FirstOrDefault();
                if (first != null && AliasOf(first) is { } alias) text = alias;
            }
            else if (parts[i].Symbol is INamedTypeSymbol { ContainingType: null } s && IsSource(s) && !IsPatchLocal(s) && HasPatchLocalNested(parts, i))
            {
                text += PatchNames.Suffix;
            }
            sb.Append(text);
        }
        return sb.ToString();
    }

    /// <summary>编译期常量写成表达式：((类型)(值))，枚举值、默认参数、新增常量的访问都用它。</summary>
    public string Constant(ITypeSymbol type, object value)
    {
        if (value == null) return $"default({TypeName(type)})";
        var literal = value is string s ? SymbolDisplay.FormatLiteral(s, quote: true) : SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false);
        return $"(({TypeName(type)})({literal}))";
    }

    /// <summary>
    /// 补丁源码里要写成全名的类型：本程序集的类型（含排除热更、以元数据引用挂着的那部分）、嵌套类型（补丁类不继承原类型，按简单名找不到）、撞名的类型。
    /// </summary>
    public bool NeedsFullName(INamedTypeSymbol type) => IsSource(type) || IsExcluded(type) || type.ContainingType != null || AliasOf(type) != null;

    /// <summary>排除热更的源文件编成的元数据程序集里的类型：语义上仍是本程序集的，补丁里按外部类型处理、写全名。</summary>
    public static bool IsExcluded(ITypeSymbol type) => type.ContainingAssembly?.Name.EndsWith(ExcludedAssembly.NameSuffix, StringComparison.Ordinal) == true;

    /// <summary>顶层类型在补丁编译里和别的引用撞名时，写名字用的 extern alias；不撞名返回 null。</summary>
    string AliasOf(INamedTypeSymbol type)
    {
        while (type.ContainingType != null) type = type.ContainingType;
        if (type is IErrorTypeSymbol) return null;
        if (IsSource(type))
        {
            // 新增类型在补丁编译里是源码，源码胜过引用，不会撞
            if (IsPatchLocal(type)) return null;
            type = OriginalType(type);
        }

        var ns = type.ContainingNamespace?.IsGlobalNamespace == false ? type.ContainingNamespace.ToDisplayString() + "." : "";
        return _conflicts.IsDuplicate(ns + type.MetadataName) ? _conflicts.AliasOf(type.ContainingAssembly.Identity) : null;
    }

    bool HasPatchLocalNested(ImmutableArray<SymbolDisplayPart> parts, int i)
    {
        for (var j = i + 2; j < parts.Length && parts[j - 1].ToString() == "."; j += 2)
        {
            if (parts[j].Symbol is not INamedTypeSymbol nested) return false;
            if (IsPatchLocal(nested)) return true;
        }
        return false;
    }

    static string Signature(ISymbol s)
    {
        var prefix = (s.IsStatic ? "s:" : "i:") + s.Name;
        return s switch
        {
            IMethodSymbol m => prefix + "`" + m.Arity + "(" + string.Join(",", m.Parameters.Select(Param)) + ")" + RefKindOf(m.RefKind) + OriginalName(m.ReturnType),
            IPropertySymbol p => prefix + "[" + string.Join(",", p.Parameters.Select(Param)) + "]" + OriginalName(p.Type),
            IFieldSymbol f => prefix + ":" + OriginalName(f.Type),
            IEventSymbol e => prefix + ":" + OriginalName(e.Type),
            _ => prefix,
        };
    }

    static string Param(IParameterSymbol p) => RefKindOf(p.RefKind) + OriginalName(p.Type);

    static string RefKindOf(RefKind k) => k == RefKind.None ? "" : k + " ";
}
