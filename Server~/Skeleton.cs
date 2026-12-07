using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Air.HotReload.Server;

/// <summary>
/// 骨架：方法 / 访问器体换成 {}、表达式体换成 => default，去掉注释、失效代码与缩进，保留换行（行号不变）。
/// 字段初始值、常量、枚举、特性原样保留。没改到的文件只以骨架参与编译：声明绑定结果不变，语法树和绑定内存少一大半。
/// </summary>
static class Skeleton
{
    public static string Make(SyntaxTree tree)
    {
        var text = tree.GetText();
        var sb = new StringBuilder(text.Length / 4);
        Walk(tree.GetRoot(), text, sb);
        return sb.ToString();
    }

    // 方法体只按原文数换行，不展开体内的节点：骨架耗时大头是建节点的分配与 GC
    static void Walk(SyntaxNode node, SourceText text, StringBuilder sb)
    {
        foreach (var child in node.ChildNodesAndTokens())
        {
            if (child.IsToken)
            {
                Token(child.AsToken(), sb, true, true);
                continue;
            }
            var n = child.AsNode();
            if (n is BlockSyntax b && b.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax)
            {
                Token(b.OpenBraceToken, sb, true, false);
                LineBreaks(text, TextSpan.FromBounds(b.OpenBraceToken.Span.End, b.CloseBraceToken.SpanStart), sb);
                Token(b.CloseBraceToken, sb, false, true);
            }
            else if (n is ArrowExpressionClauseSyntax a && a.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax)
            {
                Token(a.ArrowToken, sb, true, true);
                foreach (var t in a.Expression.GetFirstToken().LeadingTrivia) Newlines(sb, t);
                sb.Append(" default");
                LineBreaks(text, a.Expression.Span, sb);
                foreach (var t in a.Expression.GetLastToken().TrailingTrivia) Newlines(sb, t);
            }
            else
            {
                Walk(n, text, sb);
            }
        }
    }

    static void Token(SyntaxToken tok, StringBuilder sb, bool leading, bool trailing)
    {
        if (leading)
        {
            foreach (var t in tok.LeadingTrivia) Newlines(sb, t);
        }
        sb.Append(' ').Append(tok.Text);
        if (trailing)
        {
            foreach (var t in tok.TrailingTrivia) Newlines(sb, t);
        }
    }

    static void LineBreaks(SourceText text, TextSpan span, StringBuilder sb)
    {
        sb.Append('\n', text.Lines.GetLinePosition(span.End).Line - text.Lines.GetLinePosition(span.Start).Line);
    }

    static void Newlines(StringBuilder sb, SyntaxTrivia t)
    {
        if (t.IsKind(SyntaxKind.EndOfLineTrivia))
        {
            sb.Append('\n');
            return;
        }
        if (t.IsKind(SyntaxKind.WhitespaceTrivia)) return;
        foreach (var c in t.ToFullString())
        {
            if (c == '\n') sb.Append('\n');
        }
    }

    /// <summary>文件里带 partial 的类型全名（嵌套用 +），排除检查用它判断 partial 类型有没有跨排除边界。</summary>
    public static string[] PartialTypeNames(SyntaxNode root)
    {
        var names = new List<string>();
        foreach (var t in root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).OfType<TypeDeclarationSyntax>())
        {
            if (t.Modifiers.Any(SyntaxKind.PartialKeyword)) names.Add(FullName(t));
        }
        return names.ToArray();
    }

    static string FullName(TypeDeclarationSyntax t)
    {
        var name = t.Identifier.ValueText + (t.TypeParameterList == null ? "" : "`" + t.TypeParameterList.Parameters.Count);
        for (var p = t.Parent; p != null; p = p.Parent)
        {
            if (p is TypeDeclarationSyntax outer) name = outer.Identifier.ValueText + (outer.TypeParameterList == null ? "" : "`" + outer.TypeParameterList.Parameters.Count) + "+" + name;
            else if (p is BaseNamespaceDeclarationSyntax ns) name = ns.Name + "." + name;
        }
        return name;
    }
}
