using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>语法层的小工具：文件里声明的类型名、去掉预处理指令。</summary>
public static class SyntaxPrep
{
    /// <summary>文件里声明的全部类型的反射全名（嵌套用 +，泛型带 `n），与 Type.FullName 一致。</summary>
    public static IEnumerable<string> DeclaredTypeNames(SyntaxNode root)
    {
        foreach (var type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var chain = type.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(LocalName);
            var ns = string.Join(".", type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString().Replace(" ", "")));
            var name = string.Join("+", chain);
            yield return ns.Length == 0 ? name : ns + "." + name;
        }
    }

    static string LocalName(BaseTypeDeclarationSyntax type)
    {
        var arity = (type as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0;
        return arity > 0 ? type.Identifier.ValueText + "`" + arity : type.Identifier.ValueText;
    }

    /// <summary>去掉预处理指令和失效代码（解析时已按宏求值）：成员拆进补丁后 #if / #endif 不再配对。</summary>
    public static SyntaxNode StripDirectives(SyntaxNode root)
    {
        var trivia = root.DescendantTrivia(descendIntoTrivia: false)
            .Where(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia))
            .ToArray();
        if (trivia.Length == 0) return root;
        return root.ReplaceTrivia(trivia, (_, _) => SyntaxFactory.Space);
    }
}

/// <summary>
/// 成员的语法 key，用来在 baseline 与当前源码之间对应同一个成员。
/// </summary>
public static class MemberKeys
{
    static readonly Regex s_Ws = new(@"\s+", RegexOptions.Compiled);

    public static Dictionary<string, SyntaxNode> Collect(SyntaxNode root)
    {
        var map = new Dictionary<string, SyntaxNode>();
        foreach (var type in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            foreach (var member in type.Members)
            {
                foreach (var (key, node) in Enumerate(member))
                {
                    map.TryAdd(key, node);
                }
            }
        }
        return map;
    }

    /// <summary>一个成员声明展开成可独立比较的单元：方法整体、属性按访问器、字段按变量。</summary>
    public static IEnumerable<(string key, SyntaxNode node)> Enumerate(MemberDeclarationSyntax member)
    {
        var typePath = TypePath(member.Parent);
        switch (member)
        {
            case MethodDeclarationSyntax m:
                yield return (typePath + "|M|" + m.Identifier.ValueText + "`" + (m.TypeParameterList?.Parameters.Count ?? 0) + Params(m.ParameterList) + Explicit(m.ExplicitInterfaceSpecifier), m);
                break;
            case ConstructorDeclarationSyntax c:
                yield return (typePath + "|C|" + (c.Modifiers.Any(SyntaxKind.StaticKeyword) ? "s" : "i") + Params(c.ParameterList), c);
                break;
            case DestructorDeclarationSyntax d:
                yield return (typePath + "|D|", d);
                break;
            case OperatorDeclarationSyntax o:
                yield return (typePath + "|O|" + o.OperatorToken.ValueText + Params(o.ParameterList), o);
                break;
            case ConversionOperatorDeclarationSyntax co:
                yield return (typePath + "|V|" + co.ImplicitOrExplicitKeyword.ValueText + Norm(co.Type) + Params(co.ParameterList), co);
                break;
            case PropertyDeclarationSyntax p:
            {
                var key = typePath + "|P|" + p.Identifier.ValueText + Explicit(p.ExplicitInterfaceSpecifier);
                yield return (key, p);
                if (p.ExpressionBody != null) yield return (key + "|get", p.ExpressionBody);
                if (p.AccessorList != null)
                {
                    foreach (var a in p.AccessorList.Accessors) yield return (key + "|" + a.Keyword.ValueText, a);
                }
                break;
            }
            case IndexerDeclarationSyntax ix:
            {
                var key = typePath + "|I|" + Params(ix.ParameterList) + Explicit(ix.ExplicitInterfaceSpecifier);
                yield return (key, ix);
                if (ix.ExpressionBody != null) yield return (key + "|get", ix.ExpressionBody);
                if (ix.AccessorList != null)
                {
                    foreach (var a in ix.AccessorList.Accessors) yield return (key + "|" + a.Keyword.ValueText, a);
                }
                break;
            }
            case FieldDeclarationSyntax f:
                foreach (var v in f.Declaration.Variables) yield return (typePath + "|F|" + v.Identifier.ValueText, v);
                break;
            case EventFieldDeclarationSyntax ef:
                foreach (var v in ef.Declaration.Variables) yield return (typePath + "|E|" + v.Identifier.ValueText, v);
                break;
            case EventDeclarationSyntax e:
                yield return (typePath + "|E|" + e.Identifier.ValueText, e);
                break;
        }
    }

    public static string TypePath(SyntaxNode node)
    {
        var sb = new StringBuilder();
        for (var n = node; n != null; n = n.Parent)
        {
            switch (n)
            {
                case BaseTypeDeclarationSyntax t:
                    sb.Insert(0, "." + t.Identifier.ValueText + "`" + ((t as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0));
                    break;
                case BaseNamespaceDeclarationSyntax ns:
                    sb.Insert(0, "." + Norm(ns.Name));
                    break;
            }
        }
        return sb.ToString();
    }

    static string Params(BaseParameterListSyntax list)
    {
        if (list == null) return "()";
        return "(" + string.Join(",", list.Parameters.Select(p => Norm(p.Modifiers.ToString()) + Norm(p.Type))) + ")";
    }

    static string Explicit(ExplicitInterfaceSpecifierSyntax s) => s == null ? "" : "@" + Norm(s.Name);

    static string Norm(SyntaxNode n) => n == null ? "" : s_Ws.Replace(n.ToString(), "");

    static string Norm(string s) => s_Ws.Replace(s, "");
}
