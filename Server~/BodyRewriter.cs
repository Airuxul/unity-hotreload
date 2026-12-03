using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 把语义编译树里的成员体改写成补丁代码：对原类型成员的引用改成显式指向原类型，
/// 新增成员改成补丁类的静态方法或 FieldStore。规则见 Documentation~/design.md 第 2 节。
/// </summary>
public sealed class BodyRewriter : CSharpSyntaxRewriter
{
    public const string Self = "__self";
    public const string InitPrefix = "__hr_init_";
    const string Rt = "global::Air.HotReload";

    readonly SemanticModel _model;
    readonly SymbolMap _map;
    readonly List<string> _warnings;
    readonly bool _hasSelf;

    public BodyRewriter(SemanticModel model, SymbolMap map, List<string> warnings, bool hasSelf)
    {
        _model = model;
        _map = map;
        _warnings = warnings;
        _hasSelf = hasSelf;
    }

    ISymbol SymbolOf(SyntaxNode node)
    {
        var info = _model.GetSymbolInfo(node);
        if (info.Symbol != null) return info.Symbol;
        return info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null;
    }

    void Warn(SyntaxNode node, string message)
    {
        var line = node.GetLocation().GetLineSpan();
        _warnings.Add($"{Path.GetFileName(line.Path)}({line.StartLinePosition.Line + 1}): {message}");
    }

    static ExpressionSyntax Expr(string text, SyntaxNode trivia) => SyntaxFactory.ParseExpression(text).WithTriviaFrom(trivia);

    ExpressionSyntax SelfExpr(SyntaxNode trivia)
    {
        if (!_hasSelf) Warn(trivia, "静态上下文里出现了实例成员访问");
        return SyntaxFactory.IdentifierName(Self).WithTriviaFrom(trivia);
    }

    // ───────────── 位置判断 ─────────────

    static bool IsNamePartOfAccess(SimpleNameSyntax node)
    {
        return node.Parent switch
        {
            MemberAccessExpressionSyntax ma => ma.Name == node,
            QualifiedNameSyntax qn => qn.Right == node,
            MemberBindingExpressionSyntax => true,
            AliasQualifiedNameSyntax aq => aq.Name == node,
            NameColonSyntax => true,
            NameEqualsSyntax => true,
            _ => false,
        };
    }

    static bool IsObjectInitializerTarget(SyntaxNode node)
    {
        return node.Parent is AssignmentExpressionSyntax assign
               && assign.Left == node
               && assign.Parent is InitializerExpressionSyntax init
               && (init.IsKind(SyntaxKind.ObjectInitializerExpression) || init.IsKind(SyntaxKind.WithInitializerExpression));
    }

    static bool IsEventAddRemoveTarget(SyntaxNode node)
    {
        return node.Parent is AssignmentExpressionSyntax assign
               && assign.Left == node
               && (assign.IsKind(SyntaxKind.AddAssignmentExpression) || assign.IsKind(SyntaxKind.SubtractAssignmentExpression));
    }

    static bool IsInvoked(SyntaxNode node) => node.Parent is InvocationExpressionSyntax inv && inv.Expression == node;

    static bool IsMemberSymbol(ISymbol s)
    {
        return s is IFieldSymbol or IPropertySymbol or IEventSymbol
               || s is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ReducedExtension };
    }

    // ───────────── 新增成员 ─────────────

    string FieldKey(IFieldSymbol f) => SymbolMap.OriginalName(f.ContainingType).Replace("global::", "") + "::" + f.Name;

    static bool HasInitializer(IFieldSymbol f)
    {
        return f.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<VariableDeclaratorSyntax>().Any(v => v.Initializer != null);
    }

    string NewFieldAccess(IFieldSymbol f, string ownerText)
    {
        var type = SymbolMap.OriginalName(f.Type);
        var init = HasInitializer(f) ? SymbolMap.PatchName(f.ContainingType) + "." + InitPrefix + f.Name : "null";
        return f.IsStatic
            ? $"{Rt}.FieldStore<{type}>.Static(\"{FieldKey(f)}\", {init})"
            : $"{Rt}.FieldStore<{type}>.Ref({ownerText}, \"{FieldKey(f)}\", {init})";
    }

    // 实例成员访问：receiver 已改写好
    ExpressionSyntax InstanceAccess(ExpressionSyntax receiver, ISymbol member, SimpleNameSyntax name, SyntaxNode original)
    {
        if (SymbolMap.IsSourceMember(member) && _map.IsNew(member))
        {
            switch (member)
            {
                case IFieldSymbol f:
                    return Expr(NewFieldAccess(f, receiver.ToString()), original);
                case IMethodSymbol m when !IsInvoked(original):
                    return NewMethodGroupLambda(m, receiver, original);
                case IMethodSymbol:
                    break; // 由 VisitInvocationExpression 处理
                default:
                    Warn(original, $"新增的{KindName(member)} {member.Name} 暂不支持热更，需要全量编译");
                    break;
            }
        }

        if (member is IEventSymbol e && SymbolMap.IsSource(e.ContainingType) && !IsEventAddRemoveTarget(original))
        {
            return Expr($"{Rt}.HR.EventField<{SymbolMap.OriginalName(e.Type)}>({receiver}, typeof({SymbolMap.OriginalName(e.ContainingType)}), \"{e.Name}\")", original);
        }

        return SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver.WithoutTrivia(), name.WithoutTrivia()).WithTriviaFrom(original);
    }

    ExpressionSyntax StaticAccess(ISymbol member, SimpleNameSyntax name, SyntaxNode original)
    {
        if (!SymbolMap.IsSourceMember(member)) return null;

        if (_map.IsNew(member))
        {
            switch (member)
            {
                case IFieldSymbol { IsConst: true } c:
                    return Expr(SymbolMap.PatchName(c.ContainingType) + "." + c.Name, original);
                case IFieldSymbol f:
                    return Expr(NewFieldAccess(f, null), original);
                case IMethodSymbol m:
                    return Expr(SymbolMap.PatchName(m.ContainingType) + "." + name.WithoutTrivia(), original);
                default:
                    Warn(original, $"新增的静态{KindName(member)} {member.Name} 暂不支持热更，需要全量编译");
                    break;
            }
        }

        if (member is IEventSymbol e && !IsEventAddRemoveTarget(original))
        {
            return Expr($"{Rt}.HR.EventField<{SymbolMap.OriginalName(e.Type)}>(null, typeof({SymbolMap.OriginalName(e.ContainingType)}), \"{e.Name}\")", original);
        }

        return Expr(SymbolMap.OriginalName(member.ContainingType) + "." + name.WithoutTrivia(), original);
    }

    ExpressionSyntax NewMethodGroupLambda(IMethodSymbol m, ExpressionSyntax receiver, SyntaxNode original)
    {
        if (_model.GetTypeInfo(original).ConvertedType is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke })
        {
            Warn(original, $"新增方法 {m.Name} 作为方法组使用时无法确定委托类型");
            return Expr(m.Name, original);
        }
        var args = string.Join(", ", invoke.Parameters.Select((_, i) => "__a" + i));
        var call = SymbolMap.PatchName(m.ContainingType) + "." + m.Name + "(" + (m.IsStatic ? args : receiver + (args.Length > 0 ? ", " + args : "")) + ")";
        return Expr("(" + args + ") => " + call, original);
    }

    static string KindName(ISymbol s) => s switch
    {
        IPropertySymbol => "属性",
        IEventSymbol => "事件",
        IMethodSymbol => "方法",
        _ => "成员",
    };

    // ───────────── Visit ─────────────

    public override SyntaxNode VisitThisExpression(ThisExpressionSyntax node) => SelfExpr(node);

    // 插值 {global::X} 里的 ':' 会被当成格式说明符，改写出全名后要加括号
    public override SyntaxNode VisitInterpolation(InterpolationSyntax node)
    {
        var rewritten = (InterpolationSyntax)base.VisitInterpolation(node);
        if (rewritten.Expression is not ParenthesizedExpressionSyntax && rewritten.Expression.ToString().Contains("::"))
        {
            rewritten = rewritten.WithExpression(SyntaxFactory.ParenthesizedExpression(rewritten.Expression.WithoutTrivia()));
        }
        return rewritten;
    }

    public override SyntaxNode VisitIdentifierName(IdentifierNameSyntax node) => VisitSimpleName(node, node);

    public override SyntaxNode VisitGenericName(GenericNameSyntax node)
    {
        var rewritten = (GenericNameSyntax)base.VisitGenericName(node);
        return VisitSimpleName(node, rewritten);
    }

    SyntaxNode VisitSimpleName(SimpleNameSyntax node, SimpleNameSyntax rewritten)
    {
        if (node is IdentifierNameSyntax { IsVar: true }) return rewritten;
        if (IsNamePartOfAccess(node) || IsObjectInitializerTarget(node)) return rewritten;

        var sym = SymbolOf(node);
        switch (sym)
        {
            case INamedTypeSymbol t when SymbolMap.IsSource(t):
                return SyntaxFactory.ParseTypeName(SymbolMap.OriginalName(t)).WithTriviaFrom(node);
            case { } m when IsMemberSymbol(m) && !m.IsStatic && m is not IMethodSymbol { MethodKind: MethodKind.ReducedExtension }:
                return InstanceAccess(SelfExpr(node), m, rewritten, node);
            case { } m when IsMemberSymbol(m) && m.IsStatic:
                return StaticAccess(m, rewritten, node) ?? rewritten;
            default:
                return rewritten;
        }
    }

    public override SyntaxNode VisitQualifiedName(QualifiedNameSyntax node)
    {
        if (SymbolOf(node) is INamedTypeSymbol t && SymbolMap.IsSource(t))
        {
            return SyntaxFactory.ParseTypeName(SymbolMap.OriginalName(t)).WithTriviaFrom(node);
        }
        return base.VisitQualifiedName(node);
    }

    public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        if (node.Expression is BaseExpressionSyntax)
        {
            return node.WithName((SimpleNameSyntax)Visit(node.Name));
        }

        var sym = SymbolOf(node);
        if (sym is INamedTypeSymbol t && SymbolMap.IsSource(t))
        {
            return Expr(SymbolMap.OriginalName(t), node);
        }

        var name = (SimpleNameSyntax)Visit(node.Name);
        if (sym != null && IsMemberSymbol(sym) && SymbolMap.IsSourceMember(sym) && sym is not IMethodSymbol { MethodKind: MethodKind.ReducedExtension })
        {
            if (sym.IsStatic)
            {
                return StaticAccess(sym, name, node);
            }
            var receiver = (ExpressionSyntax)Visit(node.Expression);
            return InstanceAccess(receiver, sym, name, node);
        }

        return node.WithExpression((ExpressionSyntax)Visit(node.Expression)).WithName(name);
    }

    public override SyntaxNode VisitMemberBindingExpression(MemberBindingExpressionSyntax node)
    {
        var sym = SymbolOf(node);
        if (sym != null && SymbolMap.IsSourceMember(sym) && _map.IsNew(sym))
        {
            Warn(node, $"?. 访问新增成员 {sym.Name} 暂不支持，请改成先判空再访问");
        }
        return base.VisitMemberBindingExpression(node);
    }

    public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        if (node.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" })
        {
            var constant = _model.GetConstantValue(node);
            if (constant.HasValue && constant.Value is string s)
            {
                return SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(s)).WithTriviaFrom(node);
            }
        }

        if (SymbolOf(node) is IMethodSymbol called)
        {
            var target = called.ReducedFrom ?? called;
            if (SymbolMap.IsSourceMember(target) && _map.IsNew(target))
            {
                return RewriteNewMethodCall(node, called, target);
            }
        }

        return base.VisitInvocationExpression(node);
    }

    SyntaxNode RewriteNewMethodCall(InvocationExpressionSyntax node, IMethodSymbol called, IMethodSymbol target)
    {
        var args = node.ArgumentList.Arguments.Select(a => (ArgumentSyntax)Visit(a)).ToList();
        SimpleNameSyntax name = node.Expression switch
        {
            MemberAccessExpressionSyntax ma => ma.Name,
            SimpleNameSyntax sn => sn,
            _ => null,
        };
        if (name == null)
        {
            Warn(node, $"新增方法 {target.Name} 的调用形式暂不支持");
            return base.VisitInvocationExpression(node);
        }
        if (target.IsGenericMethod)
        {
            Warn(node, $"新增泛型方法 {target.Name} 暂不支持热更");
        }

        ExpressionSyntax receiver = null;
        if (called.ReducedFrom != null || !target.IsStatic)
        {
            receiver = node.Expression switch
            {
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => SelfExpr(ma.Expression),
                MemberAccessExpressionSyntax ma => (ExpressionSyntax)Visit(ma.Expression),
                _ => SelfExpr(node.Expression),
            };
            args.Insert(0, SyntaxFactory.Argument(receiver.WithoutTrivia()));
        }

        var callee = SyntaxFactory.ParseExpression(SymbolMap.PatchName(target.ContainingType) + "." + name.WithoutTrivia());
        return SyntaxFactory.InvocationExpression(callee, SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(args))).WithTriviaFrom(node);
    }
}
