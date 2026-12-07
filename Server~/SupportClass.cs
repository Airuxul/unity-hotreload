using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 每个补丁程序集一个 [AirHRPatchSupport] 静态类，放 C# 源码里写不出来、要靠函数指针做的东西：
/// 原方法的 MethodBase 字段、非虚调用桩（base.M()、构造函数链）、装在原方法入口上的分发函数。
/// TreeEmitter / BodyRewriter 按需登记，同一目标只生成一份；所有文件生成完后单独编成一棵树。
/// </summary>
public sealed class SupportClass
{
    const string Rt = PatchNames.Runtime;
    const string Name = "global::Air.HotReload.Generated.__HR_Support";

    readonly SymbolMap _map;
    readonly Dictionary<IMethodSymbol, string> _fields = new(SymbolEqualityComparer.Default);
    readonly Dictionary<(string from, IMethodSymbol target), string> _calls = new();
    readonly HashSet<IMethodSymbol> _dispatched = new(SymbolEqualityComparer.Default);
    readonly StringBuilder _members = new();

    public SupportClass(SymbolMap map)
    {
        _map = map;
    }

    public bool IsEmpty => _members.Length == 0;

    // 参数是 string：StringBuilder.AppendLine($"...") 会边求值边追加，插值里调用 MethodField 时它的字段会插进这一行中间
    void Add(string line) => _members.AppendLine(line);

    /// <summary>原方法的 MethodBase 字段名（不带类名），给特性参数用。</summary>
    public string MethodField(IMethodSymbol method)
    {
        if (_fields.TryGetValue(method, out var name)) return name;
        name = "__hr_m" + _fields.Count;
        _fields.Add(method, name);

        var args = new List<string> { $"typeof({_map.TypeName(method.ContainingType)})", Literal(method.MetadataName) };
        args.AddRange(method.Parameters.Select(p => $"typeof({_map.TypeName(p.Type)})" + (p.RefKind == RefKind.None ? "" : ".MakeByRefType()")));
        Add($"public static readonly global::System.Reflection.MethodBase {name} = {Rt}.AirHRRuntime.Method({string.Join(", ", args)});");
        return name;
    }

    /// <summary>
    /// from 的方法体里 base.M(...) / base.P 的调用桩：from 之上最近的实现（新增 override 优先）。
    /// 返回桩的全名，调用写成 桩(__self, 原实参)：参数名、默认值、params 都照抄 target，实参原样绑定。
    /// </summary>
    public string BaseCall(INamedTypeSymbol from, IMethodSymbol target)
    {
        var fromName = _map.TypeName(from);
        return Call(fromName, target, $"{Rt}.AirHRRuntime.Base(typeof({fromName}), {MethodField(target)})");
    }

    /// <summary>直接调 target 入口的调用桩：构造函数链 this(...) / base(...)、签名变化后旧方法转发到仍在的重载。不走重载决议。</summary>
    public string DirectCall(IMethodSymbol target)
    {
        return Call("", target, $"{Rt}.AirHRRuntime.Entry({MethodField(target)})");
    }

    /// <summary>装在 target 入口上的分发函数。removed：target 已从源码删掉。</summary>
    public void Dispatcher(IMethodSymbol target, bool removed)
    {
        if (!_dispatched.Add(target)) return;
        Add($"[{Rt}.AirHRPatchDispatch(\"{MethodField(target)}\"{(removed ? ", Removed = true" : "")})]");
        Add(Stub("__hr_dispatch" + _dispatched.Count, target, $"{Rt}.AirHRRuntime.Virtual({PatchNames.Self}, {MethodField(target)})"));
    }

    string Call(string from, IMethodSymbol target, string entry)
    {
        if (!_calls.TryGetValue((from, target), out var name))
        {
            name = "__hr_call" + _calls.Count;
            _calls.Add((from, target), name);
            Add(Stub(name, target, entry));
        }
        return Name + "." + name;
    }

    /// <summary>
    /// static R name(T __self, P1 p1, ...) => ((delegate*&lt;T, P1, ..., R&gt;)entry)(__self, p1, ...);
    /// 实例方法的第一个参数是对象，与实例方法调用约定相同；静态方法没有这个参数。
    /// </summary>
    string Stub(string name, IMethodSymbol target, string entry)
    {
        var byRef = target.ContainingType.IsValueType ? "ref " : "";
        var self = byRef + _map.TypeName(target.ContainingType);
        var ret = target.MethodKind == MethodKind.Constructor ? "void" : ReturnPrefix(target.RefKind) + _map.TypeName(target.ReturnType);
        var types = target.Parameters.Select(p => ParameterPrefix(p.RefKind) + _map.TypeName(p.Type)).ToList();
        var declared = target.Parameters.Select((p, i) => Declare(p, types[i])).ToList();
        var passed = target.Parameters.Select(p => ParameterPrefix(p.RefKind) + Identifier(p.Name)).ToList();
        if (!target.IsStatic)
        {
            types.Insert(0, self);
            declared.Insert(0, self + " " + PatchNames.Self);
            passed.Insert(0, byRef + PatchNames.Self);
        }

        var signature = string.Join(", ", types.Append(ret));
        var call = $"((delegate*<{signature}>){entry})({string.Join(", ", passed)})";
        return $"private static {ret} {name}({string.Join(", ", declared)}) => {(target.RefKind == RefKind.None ? "" : "ref ")}{call};";
    }

    string Declare(IParameterSymbol p, string type)
    {
        var text = (p.IsParams ? "params " : "") + type + " " + Identifier(p.Name);
        return p.HasExplicitDefaultValue ? text + " = " + _map.Constant(p.Type, p.ExplicitDefaultValue) : text;
    }

    static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    // 参数的 In 与返回值的 RefReadOnly 在 RefKind 里是同一个值，两处分开写
    public static string ParameterPrefix(RefKind k) => k switch
    {
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        RefKind.In => "in ",
        _ => "",
    };

    public static string ReturnPrefix(RefKind k) => k switch
    {
        RefKind.Ref => "ref ",
        RefKind.RefReadOnly => "ref readonly ",
        _ => "",
    };

    static string Literal(string s) => SymbolDisplay.FormatLiteral(s, quote: true);

    public CompilationUnitSyntax Emit()
    {
        var text = $"namespace Air.HotReload.Generated {{ [{Rt}.AirHRPatchSupport] public static unsafe class __HR_Support {{\n{_members}}} }}";
        return SyntaxFactory.ParseCompilationUnit(text);
    }
}
