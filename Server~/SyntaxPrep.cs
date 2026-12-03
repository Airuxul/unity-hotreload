using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 语义分析用的源码预处理：
/// 顶层类型 X 改名为 X__HR，class 改为继承原 dll 里的 X。这样源码里写的 X 全部绑定到原类型，
/// 而 this、隐式成员、嵌套类型绑定到源码副本，改写器据此判断哪些引用要指回原类型。
/// 同时去掉所有预处理指令和失效代码（解析时已按宏求值），避免拆成员后 #if/#endif 不配对。
/// </summary>
public static class SyntaxPrep
{
    public const string Suffix = "__HR";

    public static string StripSuffix(string name) => name.Replace(Suffix, "");

    public static SyntaxTree PrepareForBinding(SyntaxTree tree)
    {
        var root = StripDirectives(tree.GetRoot());
        root = new TopLevelRenamer().Visit(root);
        return tree.WithRootAndOptions(root, tree.Options);
    }

    public static SyntaxNode StripDirectives(SyntaxNode root)
    {
        var trivia = root.DescendantTrivia(descendIntoTrivia: false)
            .Where(t => t.IsDirective || t.IsKind(SyntaxKind.DisabledTextTrivia))
            .ToArray();
        if (trivia.Length == 0) return root;
        return root.ReplaceTrivia(trivia, (_, _) => SyntaxFactory.Space);
    }

    static bool IsTopLevel(SyntaxNode node) => node.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax;

    sealed class TopLevelRenamer : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitClassDeclaration(ClassDeclarationSyntax node)
        {
            var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node);
            if (!IsTopLevel(node)) return visited;

            var name = node.Identifier.ValueText;
            visited = visited.WithIdentifier(SyntaxFactory.Identifier(name + Suffix).WithTriviaFrom(node.Identifier));
            visited = RenameCtors(visited, name);

            var isStatic = node.Modifiers.Any(SyntaxKind.StaticKeyword);
            if (isStatic)
            {
                return visited.WithBaseList(null);
            }

            // 继承原类型：this 可隐式转成原类型，减少语义分析的连带错误
            var baseName = name;
            if (node.TypeParameterList != null)
            {
                baseName += "<" + string.Join(",", node.TypeParameterList.Parameters.Select(p => p.Identifier.ValueText)) + ">";
            }
            var modifiers = SyntaxFactory.TokenList(visited.Modifiers.Where(m => !m.IsKind(SyntaxKind.SealedKeyword)));
            return visited
                .WithModifiers(modifiers)
                .WithBaseList(SyntaxFactory.BaseList(SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(
                    SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(baseName)))));
        }

        public override SyntaxNode VisitStructDeclaration(StructDeclarationSyntax node)
        {
            var visited = (StructDeclarationSyntax)base.VisitStructDeclaration(node);
            if (!IsTopLevel(node)) return visited;
            var name = node.Identifier.ValueText;
            visited = visited.WithIdentifier(SyntaxFactory.Identifier(name + Suffix)).WithBaseList(null);
            return RenameCtors(visited, name);
        }

        public override SyntaxNode VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
        {
            var visited = (InterfaceDeclarationSyntax)base.VisitInterfaceDeclaration(node);
            if (!IsTopLevel(node)) return visited;
            return visited.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.ValueText + Suffix)).WithBaseList(null);
        }

        public override SyntaxNode VisitRecordDeclaration(RecordDeclarationSyntax node)
        {
            var visited = (RecordDeclarationSyntax)base.VisitRecordDeclaration(node);
            if (!IsTopLevel(node)) return visited;
            return visited.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.ValueText + Suffix));
        }

        public override SyntaxNode VisitEnumDeclaration(EnumDeclarationSyntax node)
        {
            if (!IsTopLevel(node)) return base.VisitEnumDeclaration(node);
            return node.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.ValueText + Suffix));
        }

        public override SyntaxNode VisitDelegateDeclaration(DelegateDeclarationSyntax node)
        {
            if (!IsTopLevel(node)) return base.VisitDelegateDeclaration(node);
            return node.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.ValueText + Suffix));
        }

        static T RenameCtors<T>(T type, string oldName) where T : TypeDeclarationSyntax
        {
            var newName = oldName + Suffix;
            return type.ReplaceNodes(
                type.Members.Where(m => m is ConstructorDeclarationSyntax or DestructorDeclarationSyntax),
                (_, rewritten) => rewritten switch
                {
                    ConstructorDeclarationSyntax c => c.WithIdentifier(SyntaxFactory.Identifier(newName).WithTriviaFrom(c.Identifier)),
                    DestructorDeclarationSyntax d => d.WithIdentifier(SyntaxFactory.Identifier(newName).WithTriviaFrom(d.Identifier)),
                    _ => rewritten,
                });
        }
    }
}

/// <summary>
/// 成员的语法 key，用来在 baseline 与当前源码之间对应同一个成员。改名后的树和原树算出的 key 相同（去掉了 __HR）。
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
                    sb.Insert(0, "." + SyntaxPrep.StripSuffix(t.Identifier.ValueText) + "`" + ((t as TypeDeclarationSyntax)?.TypeParameterList?.Parameters.Count ?? 0));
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
