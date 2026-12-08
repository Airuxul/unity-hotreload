using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>改写的代码属于哪种上下文，决定 this 和隐式成员访问落到哪里。</summary>
public enum BodyScope
{
    /// <summary>补丁类的静态成员、初始值函数：没有 this。</summary>
    Static,

    /// <summary>原有类型的实例成员：this 改成 __self，base 调用改成调用桩。</summary>
    Instance,

    /// <summary>构造函数的替换体：同 Instance，另外 readonly 字段和只读自动属性可以赋值。</summary>
    Constructor,

    /// <summary>新增类型：本身就是补丁程序集里的真类型，this 原样。</summary>
    NewType,
}

/// <summary>
/// 把当前源码里的成员体改写成补丁代码。每个成员访问按 SymbolMap.Classify 的分类生成，
/// 规则见 Documentation~/design.md 第 2 节。
/// </summary>
sealed class BodyRewriter : CSharpSyntaxRewriter
{
    const string Rt = PatchNames.Runtime;

    readonly SemanticModel _model;
    readonly SymbolMap _map;
    readonly SupportClass _support;
    readonly List<AirHRNotice> _warnings;
    readonly BodyScope _scope;

    public BodyRewriter(SemanticModel model, SymbolMap map, SupportClass support, List<AirHRNotice> warnings, BodyScope scope)
    {
        _model = model;
        _map = map;
        _support = support;
        _warnings = warnings;
        _scope = scope;
    }

    bool HasSelf => _scope is BodyScope.Instance or BodyScope.Constructor;

    ISymbol SymbolOf(SyntaxNode node)
    {
        var info = _model.GetSymbolInfo(node);
        if (info.Symbol != null) return info.Symbol;
        return info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] : null;
    }

    void Warn(SyntaxNode node, string message) => _warnings.Add(PatchNotice.At(node, message));

    static ExpressionSyntax Expr(string text, SyntaxNode trivia) => SyntaxFactory.ParseExpression(text).WithTriviaFrom(trivia);

    /// <summary>this 和隐式实例成员访问的接收者。</summary>
    ExpressionSyntax ImplicitReceiver(SyntaxNode at)
    {
        if (_scope == BodyScope.NewType) return SyntaxFactory.ThisExpression().WithTriviaFrom(at);
        if (_scope == BodyScope.Static) Warn(at, "静态上下文里出现了实例成员访问");
        return SyntaxFactory.IdentifierName(PatchNames.Self).WithTriviaFrom(at);
    }

    // ───────────── 原位置标注（断点调试，见 LineDirectives） ─────────────

    // 块的点在大括号上（VisitBlock），节点本身不标
    public override SyntaxNode Visit(SyntaxNode node)
    {
        var result = base.Visit(node);
        return result != null && node is not BlockSyntax && IsSequencePoint(node) ? LineDirectives.Mark(result, node) : result;
    }

    public override SyntaxToken VisitToken(SyntaxToken token) => LineDirectives.Keep(base.VisitToken(token), token);

    /// <summary>编译器在这些语法的起点上生成序列点。</summary>
    static bool IsSequencePoint(SyntaxNode node)
    {
        return node switch
        {
            StatementSyntax or CatchClauseSyntax or CatchFilterClauseSyntax => true,
            // for / using / fixed 的声明；局部变量声明从第二个变量起每个变量一个点
            VariableDeclarationSyntax { Parent: ForStatementSyntax or UsingStatementSyntax or FixedStatementSyntax } => true,
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax d } v => d.Variables.IndexOf(v) > 0,
            TypeSyntax t when t.Parent is ForEachStatementSyntax f && f.Type == t => true,
            ExpressionSyntax e => e.Parent switch
            {
                ArrowExpressionClauseSyntax => true,
                LambdaExpressionSyntax l => l.ExpressionBody == e,
                ForStatementSyntax f => f.Condition == e || f.Initializers.Contains(e) || f.Incrementors.Contains(e),
                ForEachStatementSyntax f => f.Expression == e,
                ForEachVariableStatementSyntax f => f.Expression == e || f.Variable == e,
                SwitchExpressionArmSyntax a => a.Expression == e,
                QueryClauseSyntax or SelectOrGroupClauseSyntax or OrderingSyntax => true,
                _ => false,
            },
            _ => false,
        };
    }

    public override SyntaxNode VisitBlock(BlockSyntax node)
    {
        var block = (BlockSyntax)base.VisitBlock(node);
        return block.WithOpenBraceToken(LineDirectives.Mark(block.OpenBraceToken, node.OpenBraceToken))
            .WithCloseBraceToken(LineDirectives.Mark(block.CloseBraceToken, node.CloseBraceToken));
    }

    // foreach 每轮取下一个元素的点在 in 上
    public override SyntaxNode VisitForEachStatement(ForEachStatementSyntax node)
    {
        var rewritten = (ForEachStatementSyntax)base.VisitForEachStatement(node);
        return rewritten.WithInKeyword(LineDirectives.Mark(rewritten.InKeyword, node.InKeyword));
    }

    public override SyntaxNode VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
    {
        var rewritten = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node);
        return rewritten.WithInKeyword(LineDirectives.Mark(rewritten.InKeyword, node.InKeyword));
    }

    // switch 表达式整体一个点，从 switch 关键字到 }
    public override SyntaxNode VisitSwitchExpression(SwitchExpressionSyntax node)
    {
        var rewritten = (SwitchExpressionSyntax)base.VisitSwitchExpression(node);
        return rewritten.WithSwitchKeyword(LineDirectives.Mark(rewritten.SwitchKeyword, node.SwitchKeyword, node.CloseBraceToken.Span.End));
    }

    // do { } while (c); 的条件点从 while 到 ;
    public override SyntaxNode VisitDoStatement(DoStatementSyntax node)
    {
        var rewritten = (DoStatementSyntax)base.VisitDoStatement(node);
        return rewritten.WithWhileKeyword(LineDirectives.Mark(rewritten.WhileKeyword, node.WhileKeyword, node.SemicolonToken.Span.End));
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

    static bool IsWriteTarget(SyntaxNode node)
    {
        return node.Parent switch
        {
            AssignmentExpressionSyntax a => a.Left == node,
            PrefixUnaryExpressionSyntax u => u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression),
            PostfixUnaryExpressionSyntax => true,
            ArgumentSyntax arg => !arg.RefKindKeyword.IsKind(SyntaxKind.None),
            _ => false,
        };
    }

    // 扩展方法按普通调用改写（接收者在 this 改写时已处理），不走成员访问
    static bool IsMemberAccessSymbol(ISymbol s)
    {
        return s is IFieldSymbol or IPropertySymbol or IEventSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary };
    }

    // ───────────── 成员访问 ─────────────

    /// <summary>
    /// 按分类生成成员访问。receiver 是已改写的接收者，静态成员传 null。
    /// 返回 null 表示按普通的 receiver.name 原样输出。
    /// </summary>
    ExpressionSyntax Access(ISymbol member, ExpressionSyntax receiver, SimpleNameSyntax name, SyntaxNode original)
    {
        var owner = receiver?.WithoutTrivia().ToString();
        switch (_map.Classify(member))
        {
            // 构造函数的替换体是普通方法，C# 不让它给 readonly 字段赋值，取可写引用
            case MemberAccess.Original when _scope == BodyScope.Constructor && member is IFieldSymbol { IsReadOnly: true, IsStatic: false } && IsWriteTarget(original):
                return Expr($"{Rt}.AirHRRuntime.Writable(in {owner}.{name.WithoutTrivia()})", original);
            // 字段式事件在声明类外部只能 += / -=，补丁类在外部，读委托走反射取后备字段
            case MemberAccess.Original when member is IEventSymbol e && !IsEventAddRemoveTarget(original):
                return Expr($"{Rt}.AirHRRuntime.EventField<{_map.TypeName(e.Type)}>({owner ?? "null"}, typeof({_map.TypeName(e.ContainingType)}), \"{e.Name}\")", original);
            case MemberAccess.Original when member.IsStatic:
                return Expr(_map.TypeName(member.ContainingType) + "." + name.WithoutTrivia(), original);
            case MemberAccess.Const when member is IFieldSymbol f:
                return Expr(_map.Constant(f.Type, f.ConstantValue), original);
            case MemberAccess.Stored:
                return Expr(Store(member, owner), original);
            case MemberAccess.Accessor:
                return Expr(Call(member, PatchNames.Getter((IPropertySymbol)member), owner), original);
            case MemberAccess.Method when member.IsStatic:
                return Expr(PatchMember(member, name.WithoutTrivia().ToString()), original);
            case MemberAccess.Method when !IsInvoked(original):
                return MethodGroupLambda((IMethodSymbol)member, owner, original);
            default:
                return null;
        }
    }

    string PatchMember(ISymbol member, string name) => _map.PatchClass(member.ContainingType) + "." + name;

    /// <summary>补丁类上的静态方法调用：实例成员的 owner 作为第一个参数。</summary>
    string Call(ISymbol member, string method, string owner, string value = null)
    {
        var args = new List<string>();
        if (!member.IsStatic) args.Add(owner);
        if (value != null) args.Add(value);
        return PatchMember(member, method) + "(" + string.Join(", ", args) + ")";
    }

    string Store(ISymbol member, string owner)
    {
        var type = _map.TypeName(SymbolMap.ValueType(member));
        var init = MemberShape.Initializer(member) != null ? PatchMember(member, PatchNames.Init(member)) : "null";
        var key = PatchNames.StoreKey(member);
        return member.IsStatic
            ? $"{Rt}.AirHRFieldStore<{type}>.Static(\"{key}\", {init})"
            : $"{Rt}.AirHRFieldStore<{type}>.Ref({owner}, \"{key}\", {init})";
    }

    // 新增实例方法在补丁里是带 __self 参数的静态方法，方法组要包一层 lambda 才能转成原委托类型
    ExpressionSyntax MethodGroupLambda(IMethodSymbol m, string owner, SyntaxNode original)
    {
        if (_model.GetTypeInfo(original).ConvertedType is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke })
        {
            Warn(original, $"新增方法 {m.Name} 作为方法组使用时无法确定委托类型");
            return Expr(m.Name, original);
        }
        var args = invoke.Parameters.Select((_, i) => "__a" + i).ToList();
        var call = PatchMember(m, m.Name) + "(" + string.Join(", ", args.Prepend(owner)) + ")";
        return Expr("(" + string.Join(", ", args) + ") => " + call, original);
    }

    // ───────────── Visit ─────────────

    public override SyntaxNode VisitThisExpression(ThisExpressionSyntax node) => _scope == BodyScope.NewType ? node : ImplicitReceiver(node);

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
        if (IsNamePartOfAccess(node)) return rewritten;
        if (IsObjectInitializerTarget(node))
        {
            if (SymbolOf(node) is { } target && _map.Classify(target).IsAdded()) Warn(node, $"对象初始化器里给新增成员 {target.Name} 赋值暂不支持，请改成创建后再赋值");
            return rewritten;
        }

        var sym = SymbolOf(node);
        if (sym is INamedTypeSymbol t) return _map.NeedsFullName(t) ? FullName(t, node) : rewritten;
        if (sym == null || !IsMemberAccessSymbol(sym) || _map.Classify(sym) == MemberAccess.Local) return rewritten;

        var receiver = sym.IsStatic ? null : ImplicitReceiver(node);
        if (Access(sym, receiver, rewritten, node) is { } access) return access;
        if (receiver != null) return Dot(receiver, rewritten, node);
        // 补丁类是不继承任何类型的静态类：继承来的静态成员（MonoBehaviour 里的 Destroy 等）要写全类型名
        return _scope == BodyScope.NewType ? rewritten : Expr(_map.TypeName(sym.ContainingType) + "." + rewritten.WithoutTrivia(), node);
    }

    static ExpressionSyntax Dot(ExpressionSyntax receiver, SimpleNameSyntax name, SyntaxNode trivia)
    {
        return SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, receiver.WithoutTrivia(), name.WithoutTrivia()).WithTriviaFrom(trivia);
    }

    TypeSyntax FullName(INamedTypeSymbol type, SyntaxNode trivia) => SyntaxFactory.ParseTypeName(_map.TypeName(type)).WithTriviaFrom(trivia);

    public override SyntaxNode VisitQualifiedName(QualifiedNameSyntax node)
    {
        return SymbolOf(node) is INamedTypeSymbol t && _map.NeedsFullName(t) ? FullName(t, node) : base.VisitQualifiedName(node);
    }

    // global::X 在补丁编译里也可能撞名
    public override SyntaxNode VisitAliasQualifiedName(AliasQualifiedNameSyntax node)
    {
        return SymbolOf(node) is INamedTypeSymbol t && _map.NeedsFullName(t) ? FullName(t, node) : base.VisitAliasQualifiedName(node);
    }

    public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        if (node.Expression is BaseExpressionSyntax)
        {
            return HasSelf ? BaseAccess(node) : node.WithName((SimpleNameSyntax)Visit(node.Name));
        }

        var sym = SymbolOf(node);
        if (sym is INamedTypeSymbol t && _map.NeedsFullName(t)) return FullName(t, node);

        var name = (SimpleNameSyntax)Visit(node.Name);
        if (sym != null && IsMemberAccessSymbol(sym) && !sym.IsStatic)
        {
            var receiver = (ExpressionSyntax)Visit(node.Expression);
            return Access(sym, receiver, name, node) ?? node.WithExpression(receiver).WithName(name);
        }
        if (sym != null && IsMemberAccessSymbol(sym))
        {
            var access = Access(sym, null, name, node);
            if (access != null) return access;
        }
        return node.WithExpression((ExpressionSyntax)Visit(node.Expression)).WithName(name);
    }

    public override SyntaxNode VisitMemberBindingExpression(MemberBindingExpressionSyntax node)
    {
        if (SymbolOf(node) is { } sym && _map.Classify(sym).IsAdded())
        {
            Warn(node, $"?. 访问新增成员 {sym.Name} 暂不支持，请改成先判空再访问");
        }
        return base.VisitMemberBindingExpression(node);
    }

    // ───────────── base 访问 ─────────────

    // 补丁方法是静态的，没有 base 可用；新增 override 也不在虚表里，编译器生成的非虚调用找不到它。
    // base 访问一律改成调用桩，由 Unity 侧从当前类型往上找实现
    INamedTypeSymbol BaseFrom(SyntaxNode node)
    {
        var type = _model.GetEnclosingSymbol(node.SpanStart)?.ContainingType;
        while (type != null && type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) type = type.ContainingType;
        return type == null ? null : _map.OriginalType(type);
    }

    string BaseCall(SyntaxNode node, IMethodSymbol target, params string[] args)
    {
        var from = BaseFrom(node);
        if (from == null || target == null || target.IsGenericMethod)
        {
            Warn(node, $"base 访问 {node} 暂不支持热更");
            return null;
        }
        return _support.BaseCall(from, target) + "(" + string.Join(", ", args.Prepend(PatchNames.Self)) + ")";
    }

    /// <summary>base.P（读）、base.field；base.M(...) 在 VisitInvocationExpression 里处理。</summary>
    SyntaxNode BaseAccess(MemberAccessExpressionSyntax node)
    {
        switch (SymbolOf(node))
        {
            case IFieldSymbol:
                return Dot(SyntaxFactory.IdentifierName(PatchNames.Self), (SimpleNameSyntax)Visit(node.Name), node);
            case IPropertySymbol p when !IsWriteTarget(node) && BaseCall(node, p.GetMethod) is { } call:
                return Expr(call, node);
            default:
                Warn(node, $"base 访问 {node} 暂不支持热更（支持 base.方法(...)、读写 base.属性）");
                return node;
        }
    }

    // ───────────── 赋值 ─────────────

    // 赋值目标没有可直接写的成员时改成函数调用：base.P = v、构造函数里的只读自动属性、新增计算属性
    public override SyntaxNode VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        if (HasSelf && node.Left is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } && SymbolOf(node.Left) is IPropertySymbol bp)
        {
            return BaseAssignment(node, bp);
        }
        if (_scope == BodyScope.Constructor && ReadOnlyAutoProperty(node.Left) is { } ro)
        {
            return ReadOnlyAutoPropertyAssignment(node, ro);
        }
        if (node.IsKind(SyntaxKind.SimpleAssignmentExpression) && SymbolOf(node.Left) is IEventSymbol ev && _map.Classify(ev) == MemberAccess.Original)
        {
            return EventFieldAssignment(node, ev);
        }
        return AddedComputedProperty(node.Left) is { } p ? ComputedPropertyAssignment(node, p) : base.VisitAssignmentExpression(node);
    }

    bool IsSimpleStatement(AssignmentExpressionSyntax node) => node.IsKind(SyntaxKind.SimpleAssignmentExpression) && node.Parent is ExpressionStatementSyntax;

    string Right(AssignmentExpressionSyntax node) => ((ExpressionSyntax)Visit(node.Right)).WithoutTrivia().ToString();

    SyntaxNode BaseAssignment(AssignmentExpressionSyntax node, IPropertySymbol p)
    {
        if (!IsSimpleStatement(node))
        {
            Warn(node, $"base.{p.Name} 只支持单独成句的 = 赋值");
            return node;
        }
        return BaseCall(node, p.SetMethod, Right(node)) is { } call ? Expr(call, node) : node;
    }

    // 只有 get 的自动属性在构造函数外没有 setter，写后备字段
    SyntaxNode ReadOnlyAutoPropertyAssignment(AssignmentExpressionSyntax node, IPropertySymbol p)
    {
        if (!IsSimpleStatement(node)) Warn(node, $"只读属性 {p.Name} 在构造函数里只支持单独成句的 = 赋值");
        var type = _map.TypeName(p.ContainingType);
        return Expr($"{Rt}.AirHRRuntime.SetField({MemberOwner(node.Left, p) ?? "null"}, typeof({type}), \"<{p.Name}>k__BackingField\", {Right(node)})", node);
    }

    // 字段式事件在声明类外部只能 += / -=，E = null 这种整体赋值写后备字段
    SyntaxNode EventFieldAssignment(AssignmentExpressionSyntax node, IEventSymbol e)
    {
        if (!IsSimpleStatement(node)) Warn(node, $"事件 {e.Name} 的整体赋值只支持单独成句");
        var type = _map.TypeName(e.ContainingType);
        return Expr($"{Rt}.AirHRRuntime.SetField({MemberOwner(node.Left, e) ?? "null"}, typeof({type}), \"{e.Name}\", {Right(node)})", node);
    }

    // 计算属性没有字段可写：赋值改成调 setter，复合赋值展开成 set(get op 右值)
    SyntaxNode ComputedPropertyAssignment(AssignmentExpressionSyntax node, IPropertySymbol p)
    {
        if (p.SetMethod == null) Warn(node, $"新增属性 {p.Name} 没有 set 访问器");
        if (node.Parent is not ExpressionStatementSyntax) Warn(node, $"新增属性 {p.Name} 的赋值只能单独成句，不能把赋值结果再拿来用");
        var owner = MemberOwner(node.Left, p);
        var right = Right(node);
        var op = node.OperatorToken.ValueText;
        var value = op == "=" ? right : $"{Call(p, PatchNames.Getter(p), owner)} {op.Substring(0, op.Length - 1)} ({right})";
        return Expr(Call(p, PatchNames.Setter(p), owner, value), node);
    }

    public override SyntaxNode VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
    {
        return RewriteIncrement(node, node.Operand, node.OperatorToken) ?? base.VisitPostfixUnaryExpression(node);
    }

    public override SyntaxNode VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
    {
        return RewriteIncrement(node, node.Operand, node.OperatorToken) ?? base.VisitPrefixUnaryExpression(node);
    }

    SyntaxNode RewriteIncrement(ExpressionSyntax node, ExpressionSyntax operand, SyntaxToken op)
    {
        if (!op.IsKind(SyntaxKind.PlusPlusToken) && !op.IsKind(SyntaxKind.MinusMinusToken)) return null;
        if (AddedComputedProperty(operand) is not { } p) return null;

        if (node.Parent is not ExpressionStatementSyntax) Warn(node, $"新增属性 {p.Name} 的 ++ / -- 只能单独成句");
        var owner = MemberOwner(operand, p);
        var value = $"{Call(p, PatchNames.Getter(p), owner)} {(op.IsKind(SyntaxKind.PlusPlusToken) ? "+" : "-")} 1";
        return Expr(Call(p, PatchNames.Setter(p), owner, value), node);
    }

    IPropertySymbol AddedComputedProperty(ExpressionSyntax target)
    {
        return SymbolOf(target) is IPropertySymbol p && _map.Classify(p) == MemberAccess.Accessor ? p : null;
    }

    // 只有 get 的自动属性：构造函数外没有 setter 可调，只能写后备字段
    IPropertySymbol ReadOnlyAutoProperty(ExpressionSyntax target)
    {
        return SymbolOf(target) is IPropertySymbol { SetMethod: null, IsStatic: false } p && _map.Classify(p) == MemberAccess.Original && MemberShape.IsAutoProperty(p) ? p : null;
    }

    string MemberOwner(ExpressionSyntax target, ISymbol p)
    {
        if (p.IsStatic) return null;
        var receiver = target is MemberAccessExpressionSyntax ma ? (ExpressionSyntax)Visit(ma.Expression) : ImplicitReceiver(target);
        return receiver.WithoutTrivia().ToString();
    }

    // ───────────── 调用 ─────────────

    // 没有实现的 partial 方法：编译器会去掉对它的调用，补丁里也去掉（它在原 dll 里不存在）
    public override SyntaxNode VisitExpressionStatement(ExpressionStatementSyntax node)
    {
        if (node.Expression is InvocationExpressionSyntax && SymbolOf(node.Expression) is IMethodSymbol { IsPartialDefinition: true, PartialImplementationPart: null })
        {
            return SyntaxFactory.EmptyStatement().WithTriviaFrom(node);
        }
        return base.VisitExpressionStatement(node);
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

        if (node.Expression is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } && HasSelf)
        {
            var args = node.ArgumentList.Arguments.Select(a => ((ArgumentSyntax)Visit(a)).WithoutTrivia().ToString()).ToArray();
            return BaseCall(node, SymbolOf(node) as IMethodSymbol, args) is { } call ? Expr(call, node) : node;
        }

        if (SymbolOf(node) is IMethodSymbol called && _map.Classify(called) == MemberAccess.Method)
        {
            return RewriteAddedMethodCall(node, called) ?? base.VisitInvocationExpression(node);
        }
        return base.VisitInvocationExpression(node);
    }

    // 新增方法在补丁类上是静态方法：o.M(a) / M(a) / o.Ext(a) 都改成 Foo__HR.M(o, a)
    SyntaxNode RewriteAddedMethodCall(InvocationExpressionSyntax node, IMethodSymbol called)
    {
        var target = called.ReducedFrom ?? called;
        SimpleNameSyntax name = node.Expression switch
        {
            MemberAccessExpressionSyntax ma => ma.Name,
            SimpleNameSyntax sn => sn,
            _ => null,
        };
        if (name == null)
        {
            Warn(node, $"新增方法 {target.Name} 的调用形式暂不支持");
            return null;
        }

        var args = node.ArgumentList.Arguments.Select(a => (ArgumentSyntax)Visit(a)).ToList();
        if (called.ReducedFrom != null || !target.IsStatic)
        {
            var receiver = node.Expression is MemberAccessExpressionSyntax ma ? (ExpressionSyntax)Visit(ma.Expression) : ImplicitReceiver(node.Expression);
            args.Insert(0, SyntaxFactory.Argument(receiver.WithoutTrivia()));
        }

        var method = name is GenericNameSyntax g ? g.Identifier.ValueText + Visit(g.TypeArgumentList).ToString() : name.Identifier.ValueText;
        var callee = SyntaxFactory.ParseExpression(PatchMember(target, method));
        return SyntaxFactory.InvocationExpression(callee, SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(args))).WithTriviaFrom(node);
    }
}
