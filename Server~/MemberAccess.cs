using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 补丁代码怎么访问一个成员。由 SymbolMap.Classify 给出，声明端（TreeEmitter）与使用端（BodyRewriter）
/// 按同一个分类生成代码，命名约定见 PatchNames。
/// </summary>
public enum MemberAccess
{
    /// <summary>不是本次源码里的类型成员（引用程序集里的成员、局部函数、lambda 等）：原样。</summary>
    External,

    /// <summary>新增类型的成员：随类型整个编进补丁，原样。</summary>
    Local,

    /// <summary>原 dll 里有：显式指回原类型。</summary>
    Original,

    /// <summary>新增常量（含新增的枚举值）：访问处内联编译期值，不生成声明。</summary>
    Const,

    /// <summary>新增字段、自动属性、字段式事件：存进 AirHRFieldStore，读写作用在返回的 ref 上。</summary>
    Stored,

    /// <summary>新增计算属性：补丁类上的 get / set 方法。</summary>
    Accessor,

    /// <summary>新增方法：补丁类上的同名方法。</summary>
    Method,

    /// <summary>
    /// 新增 override（方法、计算属性）：声明同 Method / Accessor，另带 [AirHRPatchOverride]，
    /// Unity 侧在被覆盖的原方法入口装分发函数。访问处原样，照常走虚调用。
    /// </summary>
    Override,

    /// <summary>新增但暂不支持，原因见 SymbolMap.UnsupportedReason。</summary>
    Unsupported,
}

public static class MemberAccessExtensions
{
    /// <summary>原有类型上的新增成员中，访问处要改写的那些（不论能否热更）。</summary>
    public static bool IsAdded(this MemberAccess a) => a is MemberAccess.Const or MemberAccess.Stored or MemberAccess.Accessor or MemberAccess.Method or MemberAccess.Unsupported;
}

/// <summary>
/// 补丁源码里生成的名字。声明端和使用端都从这里取，两边不会对不上。
/// 补丁类是静态类，原来的实例成员变成第一个参数为对象（Self）的静态方法。
/// </summary>
public static class PatchNames
{
    public const string Runtime = "global::Air.HotReload";

    /// <summary>原有类型 X 的补丁类名后缀：X__HR。</summary>
    public const string Suffix = "__HR";

    /// <summary>实例成员在补丁里的第一个参数：原来的 this。</summary>
    public const string Self = "__self";

    /// <summary>新增字段 / 自动属性 / 字段式事件的初始值函数。</summary>
    public static string Init(ISymbol member) => "__hr_init_" + member.Name;

    public static string Getter(IPropertySymbol p) => "__hr_get_" + Identifier(p.MetadataName);

    public static string Setter(IPropertySymbol p) => "__hr_set_" + Identifier(p.MetadataName);

    /// <summary>方法、访问器、构造函数在补丁类上的名字（修改、新增、新增 override 都用它）。</summary>
    public static string Method(IMethodSymbol m) => m switch
    {
        { AssociatedSymbol: IPropertySymbol p, MethodKind: MethodKind.PropertyGet } => Getter(p),
        { AssociatedSymbol: IPropertySymbol p, MethodKind: MethodKind.PropertySet } => Setter(p),
        { MethodKind: MethodKind.Constructor } => "__hr_ctor",
        { MethodKind: MethodKind.UserDefinedOperator } => "__hr_" + m.MetadataName,
        // 转换运算符只靠返回类型区分重载，名字里带上返回类型
        { MethodKind: MethodKind.Conversion } => "__hr_" + m.MetadataName + "_" + Identifier(m.ReturnType.ToDisplayString()),
        { MethodKind: MethodKind.ExplicitInterfaceImplementation } => "__hr_explicit_" + Identifier(m.Name),
        _ => m.Name,
    };

    /// <summary>签名变了的旧方法的转发体，index 在补丁类内区分同名旧重载。</summary>
    public static string Forwarder(IMethodSymbol old, int index) => "__hr_forward" + index + "_" + old.Name;

    /// <summary>构造函数替换体里，partial 类型第 part 个部分的实例字段初始值。</summary>
    public static string FieldInitializers(int part) => "__hr_fields_" + part;

    /// <summary>AirHRFieldStore 里的键：原类型全名::成员名。</summary>
    public static string StoreKey(ISymbol member) => member.ContainingType.ToDisplayString() + "::" + member.Name;

    static string Identifier(string name) => new(name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray());
}

/// <summary>从声明语法看成员的形态：自动属性、字段式事件、初始值。</summary>
public static class MemberShape
{
    static IEnumerable<SyntaxNode> Nodes(ISymbol s) => s.DeclaringSyntaxReferences.Select(r => r.GetSyntax());

    /// <summary>{ get; set; } 这类访问器都没有方法体的属性：按字段存。</summary>
    public static bool IsAutoProperty(IPropertySymbol p)
    {
        return Nodes(p).OfType<PropertyDeclarationSyntax>().Any(d =>
            d.ExpressionBody == null && d.AccessorList != null && d.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null));
    }

    /// <summary>字段式事件（event Action E;），没有自定义 add / remove。</summary>
    public static bool IsFieldLike(IEventSymbol e) => Nodes(e).All(n => n is VariableDeclaratorSyntax);

    /// <summary>字段 / 自动属性 / 字段式事件的初始值表达式，没有返回 null。</summary>
    public static ExpressionSyntax Initializer(ISymbol member)
    {
        foreach (var n in Nodes(member))
        {
            switch (n)
            {
                case VariableDeclaratorSyntax { Initializer: { } v }:
                    return v.Value;
                case PropertyDeclarationSyntax { Initializer: { } p }:
                    return p.Value;
            }
        }
        return null;
    }
}
