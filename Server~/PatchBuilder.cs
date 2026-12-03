using System.Diagnostics;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Air.HotReload.Server;

public sealed class PatchResult
{
    public int Id;
    public bool Ok;
    public bool Empty;
    public string Dll;
    public string Pdb;
    public string SourceDir;
    public int Methods;
    public long Ms;
    public List<string> Files = new();
    public List<string> Warnings = new();
    public List<string> Errors = new();
}

public sealed class PatchBuilder
{
    const string Rt = "global::Air.HotReload";

    static readonly HashSet<string> s_UnityMessages = new()
    {
        "Awake", "Start", "Update", "LateUpdate", "FixedUpdate", "OnEnable", "OnDisable", "OnDestroy",
        "OnGUI", "OnValidate", "OnApplicationPause", "OnApplicationFocus", "OnApplicationQuit",
        "OnTriggerEnter", "OnTriggerExit", "OnCollisionEnter", "OnCollisionExit", "OnBecameVisible", "OnBecameInvisible",
    };

    readonly Workspace _ws;
    readonly List<IPatchRewriter> _plugins;
    readonly string _outputDir;
    readonly string _sessionId;
    int _nextId;

    public PatchBuilder(Workspace ws, List<IPatchRewriter> plugins, string outputDir, string sessionId)
    {
        _ws = ws;
        _plugins = plugins;
        _outputDir = outputDir;
        _sessionId = sessionId;
    }

    public PatchResult Build(AssemblyModel asm, IReadOnlyCollection<string> touchedFiles)
    {
        var sw = Stopwatch.StartNew();
        var result = new PatchResult { Id = ++_nextId };

        var files = CollectFiles(asm, touchedFiles);
        result.Files.AddRange(files);
        var context = new PatchContext { AssemblyName = asm.Name, PatchId = result.Id, Files = files };

        // 1. 语义编译：当前源码（改名后）+ 原 dll
        var bindTrees = new List<SyntaxTree>();
        var baselineKeys = new Dictionary<SyntaxTree, Dictionary<string, SyntaxNode>>();
        foreach (var file in files)
        {
            var text = ReadText(file);
            if (text == null)
            {
                result.Errors.Add($"读取失败：{file}");
                continue;
            }
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), asm.ParseOptions, file);
            foreach (var p in _plugins) tree = p.PreProcess(context, tree) ?? tree;
            var bindTree = SyntaxPrep.PrepareForBinding(tree);
            bindTrees.Add(bindTree);

            var baseline = _ws.GetBaseline(file);
            baselineKeys[bindTree] = baseline == null
                ? new Dictionary<string, SyntaxNode>()
                : MemberKeys.Collect(CSharpSyntaxTree.ParseText(baseline, asm.ParseOptions, file).GetRoot());
        }
        if (result.Errors.Count > 0) return Finish(result, sw);

        var originalRef = _ws.GetReference(asm.OutputPath);
        var references = asm.References.Where(File.Exists).Select(_ws.GetReference).ToList();
        references.Add(originalRef);
        if (File.Exists(_ws.RuntimeDll)) references.Add(_ws.GetReference(_ws.RuntimeDll));

        var options = RoslynAccess.CreateOptions(asm.AllowUnsafe);
        var bindCompilation = CSharpCompilation.Create("__hr_bind", bindTrees, references, options);
        if (bindCompilation.GetAssemblyOrModuleSymbol(originalRef) is not IAssemblySymbol originalAsm)
        {
            result.Errors.Add("原程序集加载失败：" + asm.OutputPath);
            return Finish(result, sw);
        }
        var map = new SymbolMap(originalAsm);

        // 2. 逐文件生成补丁源码
        var patchDir = Path.Combine(_outputDir, $"patch_{result.Id}");
        Directory.CreateDirectory(patchDir);
        result.SourceDir = patchDir;
        var patchTrees = new List<SyntaxTree>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // partial 类型的多个部分只在第一个部分上生成 [PatchOf]、基类和 __self
        var primaryDone = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var bindTree in bindTrees)
        {
            var emitter = new TreeEmitter(bindCompilation.GetSemanticModel(bindTree), map, baselineKeys[bindTree], result.Warnings, primaryDone);
            var root = emitter.Emit((CompilationUnitSyntax)bindTree.GetRoot());
            result.Methods += emitter.PatchedMethods;
            if (root == null) continue;

            foreach (var p in _plugins) root = p.PostProcess(context, root) ?? root;

            var name = Path.GetFileNameWithoutExtension(bindTree.FilePath);
            var unique = name;
            for (var i = 2; !usedNames.Add(unique); i++) unique = name + "_" + i;
            var path = Path.Combine(patchDir, unique + ".cs");
            var text = root.NormalizeWhitespace().ToFullString();
            File.WriteAllText(path, text, Encoding.UTF8);
            patchTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), asm.ParseOptions, path));
        }
        result.Warnings.AddRange(context.Warnings);

        if (patchTrees.Count == 0)
        {
            result.Ok = true;
            result.Empty = true;
            return Finish(result, sw);
        }

        // 3. 编译补丁程序集
        var asmName = $"AirHR.{asm.Name}.{_sessionId}.{result.Id}";
        var compilation = CSharpCompilation.Create(asmName, patchTrees, references, options);
        var dll = Path.Combine(patchDir, asmName + ".dll");
        var pdb = Path.Combine(patchDir, asmName + ".pdb");
        using (var peStream = File.Create(dll))
        using (var pdbStream = File.Create(pdb))
        {
            var emit = compilation.Emit(peStream, pdbStream, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: pdb));
            result.Ok = emit.Success;
            var diagnostics = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (!result.Ok && diagnostics.Count == 0) diagnostics = emit.Diagnostics.ToList();
            foreach (var d in diagnostics.Take(20))
            {
                var span = d.Location.GetLineSpan();
                var where = span.Path == null ? "" : $"{Path.GetFileName(span.Path)}({span.StartLinePosition.Line + 1}): ";
                result.Errors.Add($"{where}{d.Severity} {d.Id} {d.GetMessage()}");
            }
            if (!result.Ok && result.Errors.Count == 0) result.Errors.Add("Roslyn 未给出诊断信息");
        }
        if (result.Ok)
        {
            result.Dll = dll;
            result.Pdb = pdb;
        }
        return Finish(result, sw);
    }

    static PatchResult Finish(PatchResult r, Stopwatch sw)
    {
        r.Ms = sw.ElapsedMilliseconds;
        return r;
    }

    List<string> CollectFiles(AssemblyModel asm, IReadOnlyCollection<string> touched)
    {
        var set = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in touched)
        {
            if (seen.Add(f)) set.Add(f);
        }
        foreach (var f in touched)
        {
            var text = ReadText(f);
            if (text == null) continue;
            var root = CSharpSyntaxTree.ParseText(text, asm.ParseOptions).GetRoot();
            var partialNames = root.DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(t => t.Modifiers.Any(SyntaxKind.PartialKeyword))
                .Select(t => t.Identifier.ValueText)
                .Distinct()
                .ToList();
            foreach (var sibling in _ws.FindPartialSiblings(asm, f, partialNames))
            {
                if (seen.Add(sibling)) set.Add(sibling);
            }
        }
        return set;
    }

    static string ReadText(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) { Thread.Sleep(50); }
        }
        return null;
    }

    /// <summary>把一棵语义编译树翻译成补丁源码。</summary>
    sealed class TreeEmitter
    {
        readonly SemanticModel _model;
        readonly SymbolMap _map;
        readonly Dictionary<string, SyntaxNode> _baseline;
        readonly List<string> _warnings;
        readonly HashSet<INamedTypeSymbol> _primaryDone;

        public int PatchedMethods;

        public TreeEmitter(SemanticModel model, SymbolMap map, Dictionary<string, SyntaxNode> baseline, List<string> warnings, HashSet<INamedTypeSymbol> primaryDone)
        {
            _primaryDone = primaryDone;
            _model = model;
            _map = map;
            _baseline = baseline;
            _warnings = warnings;
        }

        void Warn(SyntaxNode node, string message)
        {
            var line = node.GetLocation().GetLineSpan();
            _warnings.Add($"{Path.GetFileName(line.Path)}({line.StartLinePosition.Line + 1}): {message}");
        }

        bool Changed(string key, SyntaxNode current)
        {
            return !_baseline.TryGetValue(key, out var old) || !AreEquivalent(old, current, topLevel: false);
        }

        public CompilationUnitSyntax Emit(CompilationUnitSyntax root)
        {
            var members = EmitMembers(root.Members);
            if (members == null) return null;
            return root.WithMembers(members.Value).WithAttributeLists(default);
        }

        SyntaxList<MemberDeclarationSyntax>? EmitMembers(SyntaxList<MemberDeclarationSyntax> source)
        {
            var list = new List<MemberDeclarationSyntax>();
            foreach (var m in source)
            {
                switch (m)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        var inner = EmitMembers(ns.Members);
                        if (inner != null) list.Add(ns.WithMembers(inner.Value));
                        break;
                    case ClassDeclarationSyntax c:
                        var emitted = EmitClass(c);
                        if (emitted != null) list.Add(emitted);
                        break;
                    case TypeDeclarationSyntax other:
                        WarnChangedMembers(other, "struct / 接口 / record 里的改动暂不支持热更");
                        break;
                }
            }
            return list.Count == 0 ? null : List(list);
        }

        void WarnChangedMembers(TypeDeclarationSyntax type, string message)
        {
            foreach (var member in type.Members)
            {
                if (member is BaseTypeDeclarationSyntax) continue;
                if (MemberKeys.Enumerate(member).Any(e => Changed(e.key, e.node)))
                {
                    Warn(member, message);
                    return;
                }
            }
        }

        ClassDeclarationSyntax EmitClass(ClassDeclarationSyntax c)
        {
            if (_model.GetDeclaredSymbol(c) is not INamedTypeSymbol sym) return null;
            var original = _map.OriginalType(sym);
            if (original == null)
            {
                Warn(c, $"新增类型 {SyntaxPrep.StripSuffix(sym.Name)} 暂不支持热更，需要全量编译");
                return null;
            }

            var unsupported = false;
            for (var t = sym; t != null; t = t.ContainingType)
            {
                if (t.IsGenericType) unsupported = true;
            }

            var members = new List<MemberDeclarationSyntax>();
            foreach (var member in c.Members)
            {
                switch (member)
                {
                    case ClassDeclarationSyntax nested:
                        var e = EmitClass(nested);
                        if (e != null) members.Add(e);
                        break;
                    case TypeDeclarationSyntax otherType:
                        WarnChangedMembers(otherType, "struct / 接口 / record 里的改动暂不支持热更");
                        break;
                    case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                        break;
                    default:
                        PlanMember(member, unsupported, members);
                        break;
                }
            }
            if (members.Count == 0) return null;

            var modifiers = new List<SyntaxToken> { Token(SyntaxKind.PublicKeyword) };
            modifiers.Add(sym.IsStatic ? Token(SyntaxKind.StaticKeyword) : Token(SyntaxKind.AbstractKeyword));
            modifiers.Add(Token(SyntaxKind.PartialKeyword));

            var decl = ClassDeclaration(c.Identifier.WithoutTrivia()).WithModifiers(TokenList(modifiers));
            if (_primaryDone.Add(sym))
            {
                var originalName = SymbolMap.OriginalName(original);
                decl = decl.WithAttributeLists(SingletonList(AttributeList(SingletonSeparatedList(
                    Attribute(ParseName(Rt + ".PatchOf"), ParseAttributeArgumentList($"(typeof({originalName}))"))))));

                if (!sym.IsStatic)
                {
                    var head = new List<MemberDeclarationSyntax>
                    {
                        ParseMemberDeclaration($"private {originalName} {BodyRewriter.Self} => ({originalName})(object)this;"),
                    };
                    var baseType = original.BaseType;
                    if (baseType != null && baseType.SpecialType != SpecialType.System_Object)
                    {
                        decl = decl.WithBaseList(BaseList(SingletonSeparatedList<BaseTypeSyntax>(SimpleBaseType(ParseTypeName(SymbolMap.OriginalName(baseType))))));
                        var ctor = BaseCtorCall(baseType, c.Identifier.ValueText);
                        if (ctor != null) head.Add(ctor);
                    }
                    members.InsertRange(0, head);
                }
            }
            return decl.WithMembers(List(members));
        }

        // 基类没有无参构造时，补丁类需要显式构造函数才能编译（补丁类永远不会被实例化）
        static MemberDeclarationSyntax BaseCtorCall(INamedTypeSymbol baseType, string name)
        {
            var ctors = baseType.InstanceConstructors;
            if (ctors.Length == 0 || ctors.Any(x => x.Parameters.All(p => p.IsOptional || p.IsParams))) return null;
            var args = string.Join(", ", ctors[0].Parameters.Select(p => (p.RefKind == RefKind.None ? "" : "ref ") + $"default({SymbolMap.OriginalName(p.Type)})"));
            return ParseMemberDeclaration($"protected {name}() : base({args}) {{ }}");
        }

        void PlanMember(MemberDeclarationSyntax member, bool unsupportedType, List<MemberDeclarationSyntax> output)
        {
            switch (member)
            {
                case MethodDeclarationSyntax m:
                    PlanMethod(m, unsupportedType, output);
                    break;
                case PropertyDeclarationSyntax or IndexerDeclarationSyntax:
                    PlanProperty((BasePropertyDeclarationSyntax)member, unsupportedType, output);
                    break;
                case FieldDeclarationSyntax f:
                    PlanField(f, unsupportedType, output);
                    break;
                case ConstructorDeclarationSyntax:
                    WarnIfChanged(member, "构造函数的改动暂不支持热更，只在全量编译后生效");
                    break;
                case EventFieldDeclarationSyntax or EventDeclarationSyntax:
                    WarnIfChanged(member, "事件声明的新增或改动暂不支持热更");
                    break;
                case OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax or DestructorDeclarationSyntax:
                    WarnIfChanged(member, "运算符 / 析构函数的改动暂不支持热更");
                    break;
            }
        }

        void WarnIfChanged(MemberDeclarationSyntax member, string message)
        {
            if (MemberKeys.Enumerate(member).Any(e => Changed(e.key, e.node))) Warn(member, message);
        }

        void PlanMethod(MethodDeclarationSyntax m, bool unsupportedType, List<MemberDeclarationSyntax> output)
        {
            if (m.Body == null && m.ExpressionBody == null) return;
            if (_model.GetDeclaredSymbol(m) is not IMethodSymbol ms) return;

            var key = MemberKeys.Enumerate(m).First().key;
            var original = _map.OriginalMember(ms) as IMethodSymbol;
            var changed = Changed(key, m);
            var unsupported = unsupportedType || m.TypeParameterList != null || m.ExplicitInterfaceSpecifier != null;

            if (original != null)
            {
                if (!changed) return;
                if (unsupported)
                {
                    Warn(m, $"方法 {ms.Name}：泛型 / 显式接口实现 / 泛型类型里的方法暂不支持热更");
                    return;
                }
                output.Add(EmitMethod(m, ms, original.MetadataToken, staticForm: false));
                PatchedMethods++;
                return;
            }

            if (unsupported)
            {
                Warn(m, $"新增方法 {ms.Name}：泛型 / 显式接口实现 / 泛型类型里的方法暂不支持热更");
                return;
            }
            if (s_UnityMessages.Contains(ms.Name) && DerivesFrom(ms.ContainingType, "UnityEngine.MonoBehaviour"))
            {
                Warn(m, $"新增的 Unity 消息方法 {ms.Name} 不会被 Unity 调用，需要全量编译");
            }
            output.Add(EmitMethod(m, ms, null, staticForm: !ms.IsStatic));
        }

        static bool DerivesFrom(INamedTypeSymbol type, string fullName)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                if (t.ToDisplayString() == fullName) return true;
            }
            return false;
        }

        MemberDeclarationSyntax EmitMethod(MethodDeclarationSyntax m, IMethodSymbol ms, int? token, bool staticForm)
        {
            var rw = new BodyRewriter(_model, _map, _warnings, hasSelf: !ms.IsStatic);
            var parameters = m.ParameterList.Parameters.Select(p => RewriteParameter(rw, p)).ToList();
            if (staticForm)
            {
                parameters.Insert(0, Parameter(Identifier(BodyRewriter.Self)).WithType(ParseTypeName(SymbolMap.OriginalName(ms.ContainingType))));
            }

            var modifiers = new List<SyntaxToken> { Token(SyntaxKind.PublicKeyword) };
            if (ms.IsStatic || staticForm) modifiers.Add(Token(SyntaxKind.StaticKeyword));
            if (m.Modifiers.Any(SyntaxKind.AsyncKeyword)) modifiers.Add(Token(SyntaxKind.AsyncKeyword));
            if (m.Modifiers.Any(SyntaxKind.UnsafeKeyword)) modifiers.Add(Token(SyntaxKind.UnsafeKeyword));

            var decl = MethodDeclaration((TypeSyntax)rw.Visit(m.ReturnType), m.Identifier.WithoutTrivia())
                .WithModifiers(TokenList(modifiers))
                .WithParameterList(ParameterList(SeparatedList(parameters)));
            if (token != null) decl = decl.WithAttributeLists(SingletonList(PatchMethodAttribute(token.Value)));
            if (m.Body != null) return decl.WithBody((BlockSyntax)rw.Visit(m.Body));
            return decl.WithExpressionBody((ArrowExpressionClauseSyntax)rw.Visit(m.ExpressionBody)).WithSemicolonToken(Token(SyntaxKind.SemicolonToken));
        }

        static AttributeListSyntax PatchMethodAttribute(int token)
        {
            return AttributeList(SingletonSeparatedList(Attribute(ParseName(Rt + ".PatchMethod"), ParseAttributeArgumentList($"(0x{token:X8})"))));
        }

        static ParameterSyntax RewriteParameter(BodyRewriter rw, ParameterSyntax p)
        {
            return p.WithAttributeLists(default)
                .WithModifiers(TokenList(p.Modifiers.Where(t => !t.IsKind(SyntaxKind.ThisKeyword))))
                .WithType(p.Type == null ? null : (TypeSyntax)rw.Visit(p.Type))
                .WithDefault(p.Default == null ? null : (EqualsValueClauseSyntax)rw.Visit(p.Default));
        }

        void PlanProperty(BasePropertyDeclarationSyntax p, bool unsupportedType, List<MemberDeclarationSyntax> output)
        {
            if (_model.GetDeclaredSymbol(p) is not IPropertySymbol ps) return;
            var entries = MemberKeys.Enumerate(p).ToList();
            var baseKey = entries[0].key;
            var original = _map.OriginalMember(ps) as IPropertySymbol;
            if (original == null)
            {
                Warn(p, $"新增属性 {ps.Name} 暂不支持热更，可以先写成方法");
                return;
            }

            var rw = new BodyRewriter(_model, _map, _warnings, hasSelf: !ps.IsStatic);
            var accessors = new List<AccessorDeclarationSyntax>();
            var expressionBody = (p as PropertyDeclarationSyntax)?.ExpressionBody ?? (p as IndexerDeclarationSyntax)?.ExpressionBody;
            if (expressionBody != null)
            {
                if (Changed(baseKey + "|get", expressionBody) && original.GetMethod != null)
                {
                    accessors.Add(AccessorDeclaration(SyntaxKind.GetAccessorDeclaration)
                        .WithAttributeLists(SingletonList(PatchMethodAttribute(original.GetMethod.MetadataToken)))
                        .WithExpressionBody((ArrowExpressionClauseSyntax)rw.Visit(expressionBody))
                        .WithSemicolonToken(Token(SyntaxKind.SemicolonToken)));
                }
            }
            else if (p.AccessorList != null)
            {
                foreach (var a in p.AccessorList.Accessors)
                {
                    if (!Changed(baseKey + "|" + a.Keyword.ValueText, a)) continue;
                    if (a.Body == null && a.ExpressionBody == null)
                    {
                        Warn(a, $"属性 {ps.Name}：自动属性的改动暂不支持热更");
                        continue;
                    }
                    var target = a.IsKind(SyntaxKind.GetAccessorDeclaration) ? original.GetMethod : original.SetMethod;
                    if (target == null) continue;
                    var acc = AccessorDeclaration(a.Kind()).WithAttributeLists(SingletonList(PatchMethodAttribute(target.MetadataToken)));
                    acc = a.Body != null
                        ? acc.WithBody((BlockSyntax)rw.Visit(a.Body))
                        : acc.WithExpressionBody((ArrowExpressionClauseSyntax)rw.Visit(a.ExpressionBody)).WithSemicolonToken(Token(SyntaxKind.SemicolonToken));
                    accessors.Add(acc);
                }
            }
            if (accessors.Count == 0) return;
            if (unsupportedType)
            {
                Warn(p, $"属性 {ps.Name}：泛型类型里的改动暂不支持热更");
                return;
            }

            var modifiers = TokenList(new[] { Token(SyntaxKind.PublicKeyword) }.Concat(ps.IsStatic ? new[] { Token(SyntaxKind.StaticKeyword) } : Array.Empty<SyntaxToken>()));
            var type = (TypeSyntax)rw.Visit(p.Type);
            var list = AccessorList(List(accessors));
            PatchedMethods += accessors.Count;
            if (p is IndexerDeclarationSyntax ix)
            {
                var ps2 = ix.ParameterList.Parameters.Select(x => RewriteParameter(rw, x));
                output.Add(IndexerDeclaration(type).WithModifiers(modifiers).WithParameterList(BracketedParameterList(SeparatedList(ps2))).WithAccessorList(list));
            }
            else
            {
                output.Add(PropertyDeclaration(type, ((PropertyDeclarationSyntax)p).Identifier.WithoutTrivia()).WithModifiers(modifiers).WithAccessorList(list));
            }
        }

        void PlanField(FieldDeclarationSyntax f, bool unsupportedType, List<MemberDeclarationSyntax> output)
        {
            var typePath = MemberKeys.TypePath(f.Parent);
            foreach (var v in f.Declaration.Variables)
            {
                if (_model.GetDeclaredSymbol(v) is not IFieldSymbol fs) continue;
                var key = typePath + "|F|" + v.Identifier.ValueText;
                if (_map.OriginalMember(fs) != null)
                {
                    if (_baseline.ContainsKey(key) && Changed(key, v)) Warn(v, $"已有字段 {fs.Name} 的初始值改动不影响已创建的对象，全量编译后生效");
                    continue;
                }
                if (unsupportedType)
                {
                    Warn(v, $"新增字段 {fs.Name}：泛型类型里暂不支持");
                    continue;
                }

                var rw = new BodyRewriter(_model, _map, _warnings, hasSelf: false);
                var type = SymbolMap.OriginalName(fs.Type);
                if (fs.IsConst)
                {
                    output.Add(ParseMemberDeclaration($"public const {type} {fs.Name} = {rw.Visit(v.Initializer.Value)};"));
                    continue;
                }
                if (v.Initializer == null) continue;

                var value = rw.Visit(v.Initializer.Value).ToString();
                if (v.Initializer.Value is InitializerExpressionSyntax) value = $"new {type} {value}";
                output.Add(ParseMemberDeclaration($"public static readonly global::System.Func<{type}> {BodyRewriter.InitPrefix}{fs.Name} = () => {value};"));
            }
        }
    }
}
