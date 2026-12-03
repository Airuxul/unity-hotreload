using Microsoft.CodeAnalysis;

namespace Air.HotReload.Server;

/// <summary>
/// 语义编译里的“源码副本”符号 ↔ 原 dll 符号的对应。源码副本 = 本次参与补丁的文件里声明的类型及其成员。
/// </summary>
public sealed class SymbolMap
{
    readonly IAssemblySymbol _original;
    readonly Dictionary<ISymbol, ISymbol> _memberCache = new(SymbolEqualityComparer.Default);
    readonly Dictionary<ISymbol, INamedTypeSymbol> _typeCache = new(SymbolEqualityComparer.Default);

    public SymbolMap(IAssemblySymbol original)
    {
        _original = original;
    }

    public static bool IsSource(ITypeSymbol type)
    {
        return type is INamedTypeSymbol nt && nt.OriginalDefinition.Locations.Any(l => l.IsInSource);
    }

    public static bool IsSourceMember(ISymbol member) => member?.ContainingType != null && IsSource(member.ContainingType);

    /// <summary>补丁编译里的类型全名（源码副本的名字，含 __HR）。</summary>
    public static string PatchName(INamedTypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    /// <summary>原 dll 里的类型全名。</summary>
    public static string OriginalName(ITypeSymbol t) => SyntaxPrep.StripSuffix(t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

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
            var name = SyntaxPrep.StripSuffix(source.MetadataName);
            result = _original.GetTypeByMetadataName(ns + name);
        }
        _typeCache[source] = result;
        return result;
    }

    /// <summary>源码副本成员在原 dll 里的对应成员；签名（含返回类型）不一致视为不存在。</summary>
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

    public bool IsNew(ISymbol sourceMember) => IsSourceMember(sourceMember) && OriginalMember(sourceMember) == null;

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
