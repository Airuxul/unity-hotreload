using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Air.HotReload.Server;

/// <summary>
/// 把一个源文件翻译成补丁源码。原有类型 → 静态补丁类，只放改过的成员和新增成员；新增类型 → 整个编进补丁。
/// 补丁类里实例成员都写成第一个参数为对象（__self）的静态方法，替换体、新增方法、新增 override 是同一种形态。
/// 成员按 SymbolMap.Classify 分两路：Original 走“改动”（对比 baseline，替换原方法），其余走“新增”。
/// </summary>
sealed class TreeEmitter
{
    const string Rt = PatchNames.Runtime;

    static readonly HashSet<string> s_UnityMessages = new()
    {
        "Awake", "Start", "Update", "LateUpdate", "FixedUpdate", "OnEnable", "OnDisable", "OnDestroy",
        "OnGUI", "OnValidate", "OnApplicationPause", "OnApplicationFocus", "OnApplicationQuit",
        "OnTriggerEnter", "OnTriggerExit", "OnTriggerStay", "OnCollisionEnter", "OnCollisionExit", "OnCollisionStay",
        "OnTriggerEnter2D", "OnTriggerExit2D", "OnTriggerStay2D", "OnCollisionEnter2D", "OnCollisionExit2D", "OnCollisionStay2D",
        "OnMouseDown", "OnMouseUp", "OnMouseUpAsButton", "OnMouseEnter", "OnMouseExit", "OnMouseOver", "OnMouseDrag",
        "OnBecameVisible", "OnBecameInvisible", "OnDrawGizmos", "OnDrawGizmosSelected", "Reset", "OnRenderObject", "OnWillRenderObject",
        "OnPreRender", "OnPostRender", "OnRenderImage", "OnAnimatorMove", "OnAnimatorIK", "OnTransformParentChanged", "OnTransformChildrenChanged",
        "OnRectTransformDimensionsChange", "OnCanvasGroupChanged", "OnParticleCollision", "OnParticleTrigger", "OnControllerColliderHit", "OnJointBreak", "OnJointBreak2D",
    };

    /// <summary>配置里额外的 Unity 消息名（项目自定义的反射调用约定等）。在出补丁之前调。</summary>
    public static void AddUnityMessages(IEnumerable<string> names)
    {
        foreach (var n in names ?? Array.Empty<string>())
        {
            if (!string.IsNullOrWhiteSpace(n)) s_UnityMessages.Add(n.Trim());
        }
    }

    // 补丁成员一律 private：签名里会出现原类型的 private 嵌套类型，public / internal 会报 CS0051。
    // 补丁编译忽略访问检查、Unity 侧关了可见性检查，补丁类之间照样能互相调用
    const SyntaxKind MemberAccessibility = SyntaxKind.PrivateKeyword;

    readonly SemanticModel _model;
    readonly SymbolMap _map;
    readonly SupportClass _support;
    readonly Func<string, IReadOnlyDictionary<string, SyntaxNode>> _baselineOf;
    readonly List<AirHRNotice> _warnings;
    readonly HashSet<INamedTypeSymbol> _primaryDone;
    readonly Dictionary<SyntaxTree, SemanticModel> _models = new();

    public int PatchedMethods;
    public int NewTypes;
    int _forwarders;

    /// <param name="baselineOf">按文件取 baseline 的成员 key 表；key 不在表里的成员算作改动</param>
    /// <param name="primaryDone">partial 类型只在第一个部分上生成 [AirHRPatchOf]、构造函数和删除检查，跨文件共用</param>
    public TreeEmitter(SemanticModel model, SymbolMap map, SupportClass support, Func<string, IReadOnlyDictionary<string, SyntaxNode>> baselineOf,
        List<AirHRNotice> warnings, HashSet<INamedTypeSymbol> primaryDone)
    {
        _model = model;
        _map = map;
        _support = support;
        _baselineOf = baselineOf;
        _warnings = warnings;
        _primaryDone = primaryDone;
        _models[model.SyntaxTree] = model;
    }

    /// <summary>没有要进补丁的内容时返回 null。</summary>
    public CompilationUnitSyntax Emit(CompilationUnitSyntax root)
    {
        var members = EmitAll(root.Members, genericOwner: false);
        return members.Count == 0 ? null : root.WithMembers(List(members)).WithAttributeLists(default);
    }

    void Warn(SyntaxNode node, string message) => _warnings.Add(PatchNotice.At(node, message));

    // partial 类型的构造函数、字段初始值可能在别的文件里，按节点所在的树取语义模型
    SemanticModel ModelOf(SyntaxNode node)
    {
        if (!_models.TryGetValue(node.SyntaxTree, out var model))
        {
            _models[node.SyntaxTree] = model = _model.Compilation.GetSemanticModel(node.SyntaxTree);
        }
        return model;
    }

    BodyRewriter Rewriter(BodyScope scope, SyntaxNode node) => new(ModelOf(node), _map, _support, _warnings, scope);

    static BodyScope ScopeOf(ISymbol member) => member.IsStatic ? BodyScope.Static : BodyScope.Instance;

    bool Changed(string key, SyntaxNode current)
    {
        return !_baselineOf(current.SyntaxTree.FilePath).TryGetValue(key, out var old) || !AreEquivalent(old, current, topLevel: false);
    }

    bool InBaseline(string key, SyntaxNode current) => _baselineOf(current.SyntaxTree.FilePath).ContainsKey(key);

    bool AnyChanged(MemberDeclarationSyntax member) => MemberKeys.Enumerate(member).Any(e => Changed(e.key, e.node));

    // 文件不在 baseline 里（进 Play 时比 dll 新）时全部成员都算改动，“这类改动不支持”的告警无从判断，不报
    bool HasBaseline(SyntaxNode node) => _baselineOf(node.SyntaxTree.FilePath).Count > 0;

    void WarnIfChanged(MemberDeclarationSyntax member, string message)
    {
        if (HasBaseline(member) && AnyChanged(member)) Warn(member, message);
    }

    // ───────────── 类型 ─────────────

    List<MemberDeclarationSyntax> EmitAll(IEnumerable<MemberDeclarationSyntax> source, bool genericOwner)
    {
        var output = new List<MemberDeclarationSyntax>();
        foreach (var m in source) EmitDeclaration(m, genericOwner, output);
        return output;
    }

    void EmitDeclaration(MemberDeclarationSyntax m, bool genericOwner, List<MemberDeclarationSyntax> output)
    {
        switch (m)
        {
            case BaseNamespaceDeclarationSyntax ns:
                var inner = EmitAll(ns.Members, genericOwner: false);
                if (inner.Count > 0) output.Add(ns.WithMembers(List(inner)));
                break;
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax when _model.GetDeclaredSymbol(m) is INamedTypeSymbol t && _map.IsPatchLocal(t):
                output.Add(EmitNewType(m, t));
                break;
            case ClassDeclarationSyntax or StructDeclarationSyntax:
                if (EmitType((TypeDeclarationSyntax)m) is { } emitted) output.Add(emitted);
                break;
            case TypeDeclarationSyntax other:
                var changed = other.Members.FirstOrDefault(x => x is not BaseTypeDeclarationSyntax && AnyChanged(x));
                if (changed != null && HasBaseline(changed)) Warn(changed, "接口 / record 里的改动暂不支持热更");
                break;
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                break; // 已有的 enum / delegate
            default:
                EmitMember(m, genericOwner, output);
                break;
        }
    }

    /// <summary>
    /// 新增类型整个编进补丁程序集，它对原有类型的引用指回原 dll。
    /// 访问修饰改成 public：它会出现在补丁类 public 方法的签名里，否则编译报可访问性不一致。
    /// 每个补丁都重新生成一份；旧补丁创建的实例由 Unity 侧 VersionChain 在字段布局不变时转到新代码。
    /// </summary>
    MemberDeclarationSyntax EmitNewType(MemberDeclarationSyntax decl, INamedTypeSymbol sym)
    {
        NewTypes++;
        if (DerivesFrom(sym, "UnityEngine.Object"))
        {
            Warn(decl, $"新增类型 {sym.Name} 继承 UnityEngine.Object（MonoBehaviour / ScriptableObject 等），Unity 不认补丁程序集里的脚本，不能挂载或创建，需要全量编译");
        }

        var rewritten = (MemberDeclarationSyntax)Rewriter(BodyScope.NewType, decl).Visit(decl);
        var modifiers = rewritten.Modifiers.Where(t => !SyntaxFacts.IsAccessibilityModifier(t.Kind()) && !t.IsKind(SyntaxKind.FileKeyword)).ToList();
        modifiers.Insert(0, Token(SyntaxKind.PublicKeyword));
        return rewritten.WithModifiers(TokenList(modifiers));
    }

    /// <summary>原有 class / struct → 静态补丁类 X__HR（partial 各部分各一个）。</summary>
    ClassDeclarationSyntax EmitType(TypeDeclarationSyntax c)
    {
        if (_model.GetDeclaredSymbol(c) is not INamedTypeSymbol sym) return null;
        var original = _map.OriginalType(sym);
        if (original == null)
        {
            Warn(c, $"类型 {sym.Name} 在原程序集里找不到，需要全量编译");
            return null;
        }

        var generic = false;
        for (var t = sym; t != null; t = t.ContainingType) generic |= t.IsGenericType;

        var members = EmitAll(c.Members, generic);
        var primary = _primaryDone.Add(sym);
        if (!generic)
        {
            EmitConstructors(c, sym, original, primary, members);
            if (primary) EmitRemoved(sym, original, members);
        }
        if (members.Count == 0) return null;

        var modifiers = TokenList(Token(SyntaxKind.PublicKeyword), Token(SyntaxKind.StaticKeyword));
        if (c.Modifiers.Any(SyntaxKind.UnsafeKeyword)) modifiers = modifiers.Add(Token(SyntaxKind.UnsafeKeyword));
        var name = sym.ContainingType == null ? sym.Name + PatchNames.Suffix : sym.Name;
        var decl = ClassDeclaration(name).WithModifiers(modifiers.Add(Token(SyntaxKind.PartialKeyword)));
        if (primary)
        {
            decl = decl.WithAttributeLists(SingletonList(Attribute($"{Rt}.AirHRPatchOf", $"typeof({_map.TypeName(original)})")));
        }
        return decl.WithMembers(List(members));
    }

    static bool DerivesFrom(INamedTypeSymbol type, string fullName)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            if (t.ToDisplayString() == fullName) return true;
        }
        return false;
    }

    static bool IsUnityMessage(IMethodSymbol m) => !m.IsStatic && !m.IsOverride && s_UnityMessages.Contains(m.Name) && DerivesFrom(m.ContainingType, "UnityEngine.MonoBehaviour");

    // ───────────── 成员 ─────────────

    void EmitMember(MemberDeclarationSyntax member, bool genericOwner, List<MemberDeclarationSyntax> output)
    {
        switch (member)
        {
            case MethodDeclarationSyntax { Body: null, ExpressionBody: null }:
                return; // 抽象 / extern / partial 方法的定义部分
            case ConstructorDeclarationSyntax:
                return; // 按类型整体处理，见 EmitConstructors
            case DestructorDeclarationSyntax:
                WarnIfChanged(member, "析构函数的改动暂不支持热更");
                return;
        }

        foreach (var (sym, node) in Declared(member))
        {
            if (_map.Classify(sym) == MemberAccess.Original) EmitChanged(member, node, sym, genericOwner, output);
            else EmitAdded(member, node, sym, output);
        }
    }

    /// <summary>成员声明里的符号：字段和字段式事件一个变量一个，其余一个声明一个。</summary>
    IEnumerable<(ISymbol symbol, SyntaxNode node)> Declared(MemberDeclarationSyntax member)
    {
        var nodes = member is BaseFieldDeclarationSyntax f ? f.Declaration.Variables.Cast<SyntaxNode>() : new SyntaxNode[] { member };
        foreach (var node in nodes)
        {
            if (_model.GetDeclaredSymbol(node) is { } sym) yield return (sym, node);
        }
    }

    // ───────────── 原有成员：只处理改动 ─────────────

    void EmitChanged(MemberDeclarationSyntax member, SyntaxNode node, ISymbol sym, bool genericOwner, List<MemberDeclarationSyntax> output)
    {
        switch (sym)
        {
            case IMethodSymbol ms:
                EmitChangedMethod((BaseMethodDeclarationSyntax)member, ms, genericOwner, output);
                break;
            case IPropertySymbol ps:
                EmitChangedProperty((BasePropertyDeclarationSyntax)member, ps, genericOwner, output);
                break;
            case IFieldSymbol { IsStatic: true } or IEventSymbol { IsStatic: true } when node is VariableDeclaratorSyntax:
                // baseline 里没有的（例如文件不在 baseline 里）无从比较，不报
                var key = MemberKeys.Enumerate(member).First(e => e.node == node).key;
                if (InBaseline(key, node) && Changed(key, node)) Warn(node, $"静态{SymbolMap.KindName(sym)} {sym.Name} 的初始值改动不影响已经初始化的类型，全量编译后生效");
                break;
            case IFieldSymbol or IEventSymbol when node is VariableDeclaratorSyntax:
                break; // 实例字段的初始值随构造函数一起处理
            case IEventSymbol:
                WarnIfChanged(member, "事件 add / remove 的改动暂不支持热更");
                break;
        }
    }

    void EmitChangedMethod(BaseMethodDeclarationSyntax m, IMethodSymbol ms, bool genericOwner, List<MemberDeclarationSyntax> output)
    {
        if (!Changed(MemberKeys.Enumerate(m).First().key, m)) return;
        if (genericOwner || ms.IsGenericMethod)
        {
            Warn(m, $"方法 {ms.Name}：泛型方法 / 泛型类型里的方法暂不支持热更");
            return;
        }
        // struct 的 this 在补丁里是 ref 参数，C# 不允许 async / 迭代器方法带 ref 参数
        if (ms.ContainingType.IsValueType && !ms.IsStatic && (ms.IsAsync || m.DescendantNodes().OfType<YieldStatementSyntax>().Any()))
        {
            Warn(m, $"方法 {ms.Name}：struct 的 async / 迭代器方法暂不支持热更");
            return;
        }
        var original = (IMethodSymbol)_map.OriginalMember(ms);
        output.Add(EmitMethod(m, ms, AirHRPatchMethodAttribute(original)));
        PatchedMethods++;
    }

    void EmitChangedProperty(BasePropertyDeclarationSyntax p, IPropertySymbol ps, bool genericOwner, List<MemberDeclarationSyntax> output)
    {
        var baseKey = MemberKeys.Enumerate(p).First().key;
        // 先判断再生成：改写方法体时会往支持类里登记调用桩
        if (genericOwner)
        {
            if (MemberKeys.Enumerate(p).Skip(1).Any(e => Changed(e.key, e.node))) Warn(p, $"属性 {ps.Name}：泛型类型里的改动暂不支持热更");
            return;
        }
        var original = (IPropertySymbol)_map.OriginalMember(ps);
        var emitted = new List<MemberDeclarationSyntax>();

        if (ExpressionBody(p) is { } expression)
        {
            if (Changed(baseKey + "|get", expression) && original.GetMethod != null)
            {
                emitted.Add(EmitAccessor(p, ps.GetMethod, null, expression, AirHRPatchMethodAttribute(original.GetMethod)));
            }
        }
        else if (p.AccessorList != null)
        {
            foreach (var a in p.AccessorList.Accessors)
            {
                if (!Changed(baseKey + "|" + a.Keyword.ValueText, a)) continue;
                if (a.Body == null && a.ExpressionBody == null)
                {
                    if (HasBaseline(a)) Warn(a, $"属性 {ps.Name}：自动属性的改动暂不支持热更");
                    continue;
                }
                var getter = a.IsKind(SyntaxKind.GetAccessorDeclaration);
                var target = getter ? original.GetMethod : original.SetMethod;
                if (target == null) continue;
                emitted.Add(EmitAccessor(p, getter ? ps.GetMethod : ps.SetMethod, a.Body, a.ExpressionBody, AirHRPatchMethodAttribute(target)));
            }
        }
        output.AddRange(emitted);
        PatchedMethods += emitted.Count;
    }

    static ArrowExpressionClauseSyntax ExpressionBody(BasePropertyDeclarationSyntax p)
    {
        return (p as PropertyDeclarationSyntax)?.ExpressionBody ?? (p as IndexerDeclarationSyntax)?.ExpressionBody;
    }

    // ───────────── 构造函数与实例字段初始值 ─────────────

    /// <summary>
    /// 构造函数或实例字段初始值有改动时，替换原类型的全部实例构造函数（初始值是编进每个构造函数的）。
    /// 替换体：初始值 → base(...) → 方法体；this(...) 链的只调链上的构造函数。只影响之后新建的对象。
    /// partial 类型每个部分各在自己的补丁文件里生成（保留各自的 using）：本部分的初始值收成 __hr_fields_{部分序号}，
    /// 本部分声明的构造函数在这里替换，并按部分顺序调用全部初始值函数；编译器生成的无参构造函数放在第一个部分。
    /// </summary>
    void EmitConstructors(TypeDeclarationSyntax part, INamedTypeSymbol sym, INamedTypeSymbol original, bool primary, List<MemberDeclarationSyntax> output)
    {
        var declared = sym.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared).ToList();
        var initialized = sym.GetMembers().Where(m => !m.IsStatic && !m.IsImplicitlyDeclared && _map.OriginalMember(m) != null && MemberShape.Initializer(m) != null).ToList();
        var declarations = declared.Concat(initialized).SelectMany(s => s.DeclaringSyntaxReferences).Select(r => r.GetSyntax()).ToList();
        if (!declarations.Any(IsChanged)) return;

        var parts = sym.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).ToList();
        bool In(ISymbol member, SyntaxNode p) => member.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == p.SyntaxTree && p.Span.Contains(r.Span));
        var fieldInits = parts.Select((p, i) => initialized.Any(m => In(m, p)) ? PatchNames.FieldInitializers(i) : null).Where(n => n != null).ToList();

        var mine = initialized.Where(m => In(m, part)).ToList();
        if (mine.Count > 0)
        {
            var body = Block(mine.Select(m => InitializerStatement(m, original)));
            output.Add(MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), PatchNames.FieldInitializers(parts.IndexOf(part)))
                .WithModifiers(TokenList(Token(MemberAccessibility), Token(SyntaxKind.StaticKeyword)))
                .WithParameterList(ParameterList(SingletonSeparatedList(SelfParameter(original))))
                .WithBody(body));
        }

        foreach (var c in declared.Where(c => In(c, part) && _map.OriginalMember(c) == null))
        {
            Warn(c.DeclaringSyntaxReferences[0].GetSyntax(), "新增构造函数暂不支持热更，需要全量编译");
        }

        foreach (var oc in original.InstanceConstructors)
        {
            var source = declared.FirstOrDefault(c => SymbolEqualityComparer.Default.Equals(_map.OriginalMember(c), oc));
            // 源码里删掉了的构造函数：没改的调用方还会调它，保持原样
            if (source == null ? declared.Count > 0 || !primary : !In(source, part)) continue;
            var syntax = source?.DeclaringSyntaxReferences[0].GetSyntax() as ConstructorDeclarationSyntax;
            if (EmitConstructor(sym, original, oc, syntax, fieldInits) is { } emitted)
            {
                output.Add(emitted);
                PatchedMethods++;
            }
        }
    }

    bool IsChanged(SyntaxNode node)
    {
        var member = node as MemberDeclarationSyntax ?? node.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        return MemberKeys.Enumerate(member).Any(e => (e.node == node || e.node == member) && Changed(e.key, e.node));
    }

    /// <param name="syntax">源码里对应的构造函数；null 表示编译器生成的无参构造函数</param>
    /// <param name="fieldInits">各部分的初始值函数名，按部分顺序</param>
    MemberDeclarationSyntax EmitConstructor(INamedTypeSymbol sym, INamedTypeSymbol original, IMethodSymbol oc, ConstructorDeclarationSyntax syntax, List<string> fieldInits)
    {
        var statements = new List<StatementSyntax>();
        var chained = ChainedConstructor(sym, syntax);
        var at = (SyntaxNode)syntax ?? sym.DeclaringSyntaxReferences[0].GetSyntax();
        if (chained != null && SymbolEqualityComparer.Default.Equals(chained.ContainingType, sym))
        {
            // this(...)：初始值和基类构造函数由链上的那个负责
            var target = (IMethodSymbol)_map.OriginalMember(chained);
            if (target == null)
            {
                Warn(at, "this(...) 调用的是新增构造函数，暂不支持热更");
                return null;
            }
            statements.Add(ChainCall(target, syntax.Initializer.ArgumentList, syntax));
        }
        else
        {
            statements.AddRange(fieldInits.Select(name => ParseStatement($"{name}({PatchNames.Self});")));
            if (chained != null && chained.ContainingType.SpecialType != SpecialType.System_Object)
            {
                statements.Add(ChainCall(chained, syntax?.Initializer?.ArgumentList, syntax));
            }
            else if (chained == null && !sym.IsValueType)
            {
                Warn(at, $"{sym.Name} 的构造函数：找不到要调用的基类构造函数");
                return null;
            }
            else if (syntax != null && !sym.IsValueType)
            {
                // 补丁里不用调 object()，原构造函数在这里（构造函数头上）有序列点，放一个空语句占住，断点照样能停；struct 没有链调用，也没有这个点
                statements.Add(LineDirectives.Mark(EmptyStatement(), syntax.SyntaxTree, ChainSpan(syntax)));
            }
        }

        if (syntax != null)
        {
            var rw = Rewriter(BodyScope.Constructor, syntax);
            if (syntax.Body != null) statements.AddRange(((BlockSyntax)rw.Visit(syntax.Body)).Statements);
            else if (syntax.ExpressionBody != null) statements.Add(ExpressionStatement((ExpressionSyntax)rw.Visit(syntax.ExpressionBody.Expression)));
        }

        var parameters = syntax == null ? new List<ParameterSyntax>() : syntax.ParameterList.Parameters.Select(p => RewriteParameter(Rewriter(BodyScope.Static, p), p)).ToList();
        parameters.Insert(0, SelfParameter(original));
        var modifiers = TokenList(Token(MemberAccessibility), Token(SyntaxKind.StaticKeyword));
        if (syntax != null && syntax.Modifiers.Any(SyntaxKind.UnsafeKeyword)) modifiers = modifiers.Add(Token(SyntaxKind.UnsafeKeyword));
        return MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), PatchNames.Method(oc))
            .WithAttributeLists(SingletonList(AirHRPatchMethodAttribute(oc)))
            .WithModifiers(modifiers)
            .WithParameterList(ParameterList(SeparatedList(parameters)))
            .WithBody(ConstructorBlock(statements, syntax?.Body));
    }

    // 替换体的大括号对到原构造函数的大括号上，构造函数的 { / } 行下的断点也能命中
    static BlockSyntax ConstructorBlock(List<StatementSyntax> statements, BlockSyntax source)
    {
        var block = Block(statements);
        if (source == null) return block;
        return block.WithOpenBraceToken(LineDirectives.Mark(block.OpenBraceToken, source.OpenBraceToken))
            .WithCloseBraceToken(LineDirectives.Mark(block.CloseBraceToken, source.CloseBraceToken));
    }

    /// <param name="args">this(...) / base(...) 的实参；null 表示隐式的 base()</param>
    /// <param name="syntax">所在的构造函数，标序列点用；null 表示编译器生成的无参构造函数</param>
    StatementSyntax ChainCall(IMethodSymbol ctor, ArgumentListSyntax args, ConstructorDeclarationSyntax syntax)
    {
        var passed = new List<string> { (ctor.ContainingType.IsValueType ? "ref " : "") + PatchNames.Self };
        if (args != null)
        {
            var rw = Rewriter(BodyScope.Static, args);
            passed.AddRange(args.Arguments.Select(a => ((ArgumentSyntax)rw.Visit(a)).WithoutTrivia().ToString()));
        }
        var call = ParseStatement($"{_support.DirectCall(ctor)}({string.Join(", ", passed)});");
        return syntax == null ? call : LineDirectives.Mark(call, syntax.SyntaxTree, ChainSpan(syntax));
    }

    /// <summary>原构造函数里链调用的序列点：写了 base(...) / this(...) 从关键字到右括号，没写的在构造函数头上（修饰符到参数表）。</summary>
    static TextSpan ChainSpan(ConstructorDeclarationSyntax syntax)
    {
        return syntax.Initializer is { } init
            ? TextSpan.FromBounds(init.ThisOrBaseKeyword.SpanStart, init.ArgumentList.Span.End)
            : TextSpan.FromBounds(syntax.Modifiers.Count > 0 ? syntax.Modifiers[0].SpanStart : syntax.Identifier.SpanStart, syntax.ParameterList.Span.End);
    }

    /// <summary>字段初始值：readonly 字段取可写引用，自动属性和字段式事件写后备字段。</summary>
    StatementSyntax InitializerStatement(ISymbol member, INamedTypeSymbol original)
    {
        var init = MemberShape.Initializer(member);
        var type = _map.TypeName(SymbolMap.ValueType(member));
        var value = Rewriter(BodyScope.Static, init).Visit(init).ToString();
        if (init is InitializerExpressionSyntax) value = $"new {type} {value}";

        var self = PatchNames.Self;
        // 原构造函数里这个初始值的序列点：字段的第一个变量从声明开头（修饰符或类型）起，其余变量是变量本身；到变量末尾。属性的是初始值
        var span = init.Span;
        if (init.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } declarator })
        {
            var field = declaration.Parent as BaseFieldDeclarationSyntax;
            var start = declaration.Variables.IndexOf(declarator) > 0 ? declarator.SpanStart
                : field is { Modifiers.Count: > 0 } ? field.Modifiers[0].SpanStart : declaration.SpanStart;
            // 只有一个变量时到声明末尾（含分号）
            span = TextSpan.FromBounds(start, declaration.Variables.Count == 1 && field != null ? field.Span.End : declarator.Span.End);
        }
        return LineDirectives.Mark(ParseStatement(member switch
        {
            IFieldSymbol { IsReadOnly: true } => $"{Rt}.AirHRRuntime.Writable(in {self}.{member.Name}) = {value};",
            IFieldSymbol => $"{self}.{member.Name} = {value};",
            IPropertySymbol => $"{Rt}.AirHRRuntime.SetField({self}, typeof({_map.TypeName(original)}), \"<{member.Name}>k__BackingField\", ({type})({value}));",
            _ => $"{Rt}.AirHRRuntime.SetField({self}, typeof({_map.TypeName(original)}), \"{member.Name}\", ({type})({value}));",
        }), init.SyntaxTree, span);
    }

    /// <summary>
    /// 构造函数链调用的构造函数：this(...) / base(...)，没写时是隐式的 base()；struct 没有链，返回 null。
    /// 编译器生成的无参构造函数没有语法可问，按零个实参的重载规则选：基类的无参构造函数，否则唯一一个参数全可省的。
    /// </summary>
    IMethodSymbol ChainedConstructor(INamedTypeSymbol sym, ConstructorDeclarationSyntax syntax)
    {
        if (sym.IsValueType) return null;
        if (syntax != null)
        {
            var body = ModelOf(syntax).GetOperation(syntax) as IConstructorBodyOperation;
            return body?.Initializer?.Descendants().OfType<IInvocationOperation>().FirstOrDefault()?.TargetMethod;
        }
        var callable = sym.BaseType.InstanceConstructors.Where(c => c.Parameters.All(p => p.IsOptional || p.IsParams)).ToList();
        return callable.FirstOrDefault(c => c.Parameters.Length == 0) ?? (callable.Count == 1 ? callable[0] : null);
    }

    // ───────────── 删掉的成员 ─────────────

    /// <summary>
    /// 原 dll 里有、源码里没有的方法，没改的调用方还会进它的入口：
    /// - override 和 Unity 消息方法（虚调用、Unity 引擎）：装一个标了 Removed 的分发函数，调用落到基类的实现（没有就什么都不做）；
    /// - 其余普通方法：同名方法还在、能确定地接住旧调用时（签名变了），入口换成转发，见 EmitForwarder。
    /// </summary>
    void EmitRemoved(INamedTypeSymbol sym, INamedTypeSymbol original, List<MemberDeclarationSyntax> output)
    {
        var present = new HashSet<ISymbol>(sym.GetMembers().Select(_map.OriginalMember).Where(m => m != null), SymbolEqualityComparer.Default);
        foreach (var m in original.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.IsAbstract || m.IsGenericMethod || present.Contains(m)) continue;
            if (m.MethodKind is not (MethodKind.Ordinary or MethodKind.PropertyGet or MethodKind.PropertySet)) continue;
            if (!m.IsStatic && (m.IsOverride || IsUnityMessage(m))) _support.Dispatcher(m, removed: true);
            else if (m.MethodKind == MethodKind.Ordinary && !m.IsVirtual) EmitForwarder(sym, m, output);
        }
    }

    /// <summary>
    /// 签名变了的方法：没改的调用方还按旧签名调原方法。旧调用按位置原样传给新方法能确定地接住时
    /// （前面的参数一一对应、传值参数可隐式转换，多出来的参数都有默认值），旧方法的入口换成转发；
    /// 接不住（新增必填参数、删参数、调换顺序、返回类型不兼容、多个重载都接得住）就告警。
    /// 同名方法一个都不剩算作删掉，不处理：没改的调用方要是还在用它，Unity 编译本来就过不了。
    /// </summary>
    void EmitForwarder(INamedTypeSymbol sym, IMethodSymbol old, List<MemberDeclarationSyntax> output)
    {
        var sameName = sym.GetMembers(old.Name).OfType<IMethodSymbol>()
            .Where(s => s.MethodKind == MethodKind.Ordinary && s.IsStatic == old.IsStatic && !s.IsGenericMethod)
            .ToList();
        if (sameName.Count == 0) return;

        var accepting = sameName.Where(s => AcceptsCallsOf(s, old)).ToList();
        var target = accepting.Count == 1 ? accepting[0] : null;
        var access = target == null ? MemberAccess.Unsupported : _map.Classify(target);
        string reason = null;
        if (accepting.Count > 1) reason = "有多个重载都接得住旧调用";
        else if (target == null) reason = "新签名接不住旧调用";
        // 转发是非虚调用，接住旧调用的要是虚方法，override 就被绕过了
        else if (target.IsVirtual || target.IsOverride || target.IsAbstract) reason = "接住旧调用的是虚方法";
        // 新签名本身暂不支持（struct 实例成员等），EmitAdded 已在它的声明处告警
        else if (access is not (MemberAccess.Original or MemberAccess.Method)) return;
        if (reason != null)
        {
            var at = sameName[0].DeclaringSyntaxReferences[0].GetSyntax();
            if (HasBaseline(at)) Warn(at, $"原来的 {old.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)} 在源码里没有了（{reason}），没改的调用方还会跑旧代码，需要全量编译");
            return;
        }

        var names = old.Parameters.Select((_, i) => "__a" + i).ToList();
        var args = old.Parameters.Select((p, i) => SupportClass.ParameterPrefix(p.RefKind) + names[i]).ToList();
        if (!old.IsStatic) args.Insert(0, (old.ContainingType.IsValueType ? "ref " : "") + PatchNames.Self);
        // 仍在的原有重载经调用桩直接调它的入口：按名字调的话重载决议会落回旧方法自己（它还在原 dll 里）
        var callee = access == MemberAccess.Original
            ? _support.DirectCall((IMethodSymbol)_map.OriginalMember(target))
            : _map.PatchClass(target.ContainingType) + "." + PatchNames.Method(target);

        var parameters = old.Parameters.Select((p, i) => Parameter(Identifier(names[i]))
            .WithModifiers(p.RefKind == RefKind.None ? default : TokenList(ParseToken(SupportClass.ParameterPrefix(p.RefKind).Trim())))
            .WithType(ParseTypeName(_map.TypeName(p.Type)))).ToList();
        if (!old.IsStatic) parameters.Insert(0, SelfParameter(old.ContainingType));
        var returnType = old.ReturnsVoid ? "void" : SupportClass.ReturnPrefix(old.RefKind) + _map.TypeName(old.ReturnType);
        var call = (old.RefKind == RefKind.None || old.ReturnsVoid ? "" : "ref ") + $"{callee}({string.Join(", ", args)})";

        output.Add(MethodDeclaration(ParseTypeName(returnType), Identifier(PatchNames.Forwarder(old, _forwarders++)))
            .WithAttributeLists(SingletonList(AirHRPatchMethodAttribute(old)))
            .WithModifiers(TokenList(Token(MemberAccessibility), Token(SyntaxKind.StaticKeyword)))
            .WithParameterList(ParameterList(SeparatedList(parameters)))
            .WithExpressionBody(ArrowExpressionClause(ParseExpression(call)))
            .WithSemicolonToken(Token(SyntaxKind.SemicolonToken)));
        PatchedMethods++;
    }

    /// <summary>旧签名的调用 M(a0, a1, ...) 原样传给 target 能编译：ref 种类相同、ref 参数类型相同，返回值能当旧返回类型用。</summary>
    bool AcceptsCallsOf(IMethodSymbol target, IMethodSymbol old)
    {
        var tp = target.Parameters;
        var op = old.Parameters;
        if (tp.Length < op.Length) return false;
        for (var i = 0; i < op.Length; i++)
        {
            // 旧实参落到 params 上时展开与否有两种理解，不算确定
            if (tp[i].IsParams || tp[i].RefKind != op[i].RefKind) return false;
            if (!Converts(op[i].Type, tp[i].Type, exact: op[i].RefKind != RefKind.None)) return false;
        }
        if (tp.Skip(op.Length).Any(p => !p.IsOptional && !p.IsParams)) return false;
        if (old.ReturnsVoid) return true;
        if (target.ReturnsVoid || target.RefKind != old.RefKind) return false;
        return Converts(target.ReturnType, old.ReturnType, exact: old.RefKind != RefKind.None);
    }

    /// <summary>
    /// 旧签名里本程序集的类型是原 dll 的符号，新签名里是源码符号，按全名判同一类型；
    /// 隐式转换只对引用程序集里的类型判断得了（两边是同一个符号），本程序集类型之间的转换算接不住。
    /// </summary>
    bool Converts(ITypeSymbol from, ITypeSymbol to, bool exact)
    {
        if (SymbolMap.OriginalName(from) == SymbolMap.OriginalName(to)) return true;
        return !exact && _model.Compilation.ClassifyConversion(from, to).IsImplicit;
    }

    // ───────────── 新增成员：按分类生成声明，访问处由 BodyRewriter 按同一分类改写 ─────────────

    void EmitAdded(MemberDeclarationSyntax member, SyntaxNode node, ISymbol sym, List<MemberDeclarationSyntax> output)
    {
        var access = _map.Classify(sym);
        if (access == MemberAccess.Unsupported)
        {
            Warn(node, $"新增{SymbolMap.KindName(sym)} {sym.Name}：{_map.UnsupportedReason(sym)}，需要全量编译");
            return;
        }
        if (sym is IMethodSymbol ms && IsUnityMessage(ms))
        {
            Warn(node, $"新增的 Unity 消息方法 {sym.Name} 不会被 Unity 调用，需要全量编译（先写好空的 {sym.Name} 再进 Play，之后改它的方法体就能热更）");
        }

        switch (access)
        {
            case MemberAccess.Stored:
                if (MemberShape.Initializer(sym) is { } init) output.Add(InitFunc(sym, init));
                break;
            case MemberAccess.Accessor:
                output.AddRange(EmitAccessors((PropertyDeclarationSyntax)member, (IPropertySymbol)sym, _ => null));
                break;
            case MemberAccess.Method:
                output.Add(EmitMethod((MethodDeclarationSyntax)member, (IMethodSymbol)sym, null));
                break;
            case MemberAccess.Override when sym is IPropertySymbol p:
                output.AddRange(EmitAccessors((PropertyDeclarationSyntax)member, p, OverrideAttribute));
                break;
            case MemberAccess.Override:
                output.Add(EmitMethod((MethodDeclarationSyntax)member, (IMethodSymbol)sym, OverrideAttribute((IMethodSymbol)sym)));
                break;
        }
    }

    /// <summary>新增 override 的实现：标出虚表里被它覆盖的原方法，并让那个原方法的入口装上分发函数。</summary>
    AttributeListSyntax OverrideAttribute(IMethodSymbol implementation)
    {
        var overridden = implementation.OverriddenMethod;
        _support.Dispatcher(overridden, removed: false);
        return Attribute($"{Rt}.AirHRPatchOverride", $"\"{_support.MethodField(overridden)}\"");
    }

    /// <summary>
    /// Stored 成员的初始值函数，AirHRFieldStore 第一次取值时调用。写成方法不写成 Func 字段：
    /// 类型里出现原类型的 private 嵌套类型时，private 字段会报 CS0052，方法不会。
    /// </summary>
    MemberDeclarationSyntax InitFunc(ISymbol member, ExpressionSyntax initializer)
    {
        var type = _map.TypeName(SymbolMap.ValueType(member));
        var value = Rewriter(BodyScope.Static, initializer).Visit(initializer).ToString();
        if (initializer is InitializerExpressionSyntax) value = $"new {type} {value}";
        var decl = (MethodDeclarationSyntax)ParseMemberDeclaration($"private static {type} {PatchNames.Init(member)}() => {value};");
        return decl.WithExpressionBody(decl.ExpressionBody.WithExpression(LineDirectives.Mark(decl.ExpressionBody.Expression, initializer)));
    }

    // ───────────── 方法生成 ─────────────

    /// <summary>属性的 get / set 各生成一个方法；attribute 给出每个访问器的特性（没有返回 null）。</summary>
    IEnumerable<MemberDeclarationSyntax> EmitAccessors(PropertyDeclarationSyntax prop, IPropertySymbol ps, Func<IMethodSymbol, AttributeListSyntax> attribute)
    {
        AccessorDeclarationSyntax Find(SyntaxKind kind) => prop.AccessorList?.Accessors.FirstOrDefault(a => a.IsKind(kind));

        var getter = Find(SyntaxKind.GetAccessorDeclaration);
        if (prop.ExpressionBody != null || getter != null)
        {
            yield return EmitAccessor(prop, ps.GetMethod, getter?.Body, prop.ExpressionBody ?? getter?.ExpressionBody, attribute(ps.GetMethod));
        }
        if (Find(SyntaxKind.SetAccessorDeclaration) is { } setter)
        {
            yield return EmitAccessor(prop, ps.SetMethod, setter.Body, setter.ExpressionBody, attribute(ps.SetMethod));
        }
    }

    /// <summary>访问器 → 静态方法：(self, 索引参数..., value) → 属性类型 / void。</summary>
    MemberDeclarationSyntax EmitAccessor(BasePropertyDeclarationSyntax p, IMethodSymbol accessor, BlockSyntax body, ArrowExpressionClauseSyntax expression, AttributeListSyntax attribute)
    {
        var rw = Rewriter(ScopeOf(accessor), p);
        var type = (TypeSyntax)rw.Visit(p.Type);
        var parameters = new List<ParameterSyntax>();
        if (!accessor.IsStatic) parameters.Add(SelfParameter(accessor.ContainingType));
        if (p is IndexerDeclarationSyntax ix) parameters.AddRange(ix.ParameterList.Parameters.Select(x => RewriteParameter(rw, x)));

        TypeSyntax returnType = type;
        if (accessor.MethodKind == MethodKind.PropertySet)
        {
            parameters.Add(Parameter(Identifier("value")).WithType(type));
            returnType = PredefinedType(Token(SyntaxKind.VoidKeyword));
        }

        var decl = MethodDeclaration(returnType, Identifier(PatchNames.Method(accessor)))
            .WithModifiers(TokenList(Token(MemberAccessibility), Token(SyntaxKind.StaticKeyword)))
            .WithParameterList(ParameterList(SeparatedList(parameters)));
        if (attribute != null) decl = decl.WithAttributeLists(SingletonList(attribute));
        return WithBody(decl, rw, body, expression);
    }

    /// <summary>方法 / 运算符 → 静态方法，实例方法的第一个参数是对象。</summary>
    MemberDeclarationSyntax EmitMethod(BaseMethodDeclarationSyntax m, IMethodSymbol ms, AttributeListSyntax attribute)
    {
        var rw = Rewriter(ScopeOf(ms), m);
        var parameters = m.ParameterList.Parameters.Select(p => RewriteParameter(rw, p)).ToList();
        if (!ms.IsStatic) parameters.Insert(0, SelfParameter(ms.ContainingType));

        var modifiers = new List<SyntaxToken> { Token(MemberAccessibility), Token(SyntaxKind.StaticKeyword) };
        if (m.Modifiers.Any(SyntaxKind.AsyncKeyword)) modifiers.Add(Token(SyntaxKind.AsyncKeyword));
        if (m.Modifiers.Any(SyntaxKind.UnsafeKeyword)) modifiers.Add(Token(SyntaxKind.UnsafeKeyword));

        var returnType = m switch
        {
            MethodDeclarationSyntax md => md.ReturnType,
            OperatorDeclarationSyntax od => od.ReturnType,
            ConversionOperatorDeclarationSyntax cd => cd.Type,
            _ => PredefinedType(Token(SyntaxKind.VoidKeyword)),
        };
        var decl = MethodDeclaration((TypeSyntax)rw.Visit(returnType), Identifier(PatchNames.Method(ms)))
            .WithModifiers(TokenList(modifiers))
            .WithParameterList(ParameterList(SeparatedList(parameters)));
        if (m is MethodDeclarationSyntax { TypeParameterList: { } typeParameters } generic)
        {
            decl = decl.WithTypeParameterList(typeParameters).WithConstraintClauses(List(generic.ConstraintClauses.Select(c => (TypeParameterConstraintClauseSyntax)rw.Visit(c))));
        }
        if (attribute != null) decl = decl.WithAttributeLists(SingletonList(attribute));
        return WithBody(decl, rw, m.Body, m.ExpressionBody);
    }

    ParameterSyntax SelfParameter(INamedTypeSymbol type)
    {
        var parameter = Parameter(Identifier(PatchNames.Self)).WithType(ParseTypeName(_map.TypeName(type)));
        return type.IsValueType ? parameter.WithModifiers(TokenList(Token(SyntaxKind.RefKeyword))) : parameter;
    }

    static MethodDeclarationSyntax WithBody(MethodDeclarationSyntax decl, BodyRewriter rw, BlockSyntax body, ArrowExpressionClauseSyntax expression)
    {
        if (body != null) return decl.WithBody((BlockSyntax)rw.Visit(body));
        return decl.WithExpressionBody((ArrowExpressionClauseSyntax)rw.Visit(expression)).WithSemicolonToken(Token(SyntaxKind.SemicolonToken));
    }

    static AttributeListSyntax AirHRPatchMethodAttribute(IMethodSymbol original) => Attribute($"{Rt}.AirHRPatchMethod", $"0x{original.MetadataToken:X8}");

    static AttributeListSyntax Attribute(string name, string args)
    {
        return AttributeList(SingletonSeparatedList(SyntaxFactory.Attribute(ParseName(name), ParseAttributeArgumentList($"({args})"))));
    }

    static ParameterSyntax RewriteParameter(BodyRewriter rw, ParameterSyntax p)
    {
        return p.WithAttributeLists(default)
            .WithModifiers(TokenList(p.Modifiers.Where(t => !t.IsKind(SyntaxKind.ThisKeyword))))
            .WithType(p.Type == null ? null : (TypeSyntax)rw.Visit(p.Type))
            .WithDefault(p.Default == null ? null : (EqualsValueClauseSyntax)rw.Visit(p.Default));
    }
}
