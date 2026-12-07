using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Air.HotReload.Server;

/// <summary>
/// 补丁要访问原类型的 private / internal / protected 成员。Roslyn 的公开 API 没有关访问检查的开关，
/// 这里用它给调试器表达式求值器用的内部开关 BinderFlags.IgnoreAccessibility。
/// </summary>
public static class RoslynAccess
{
    static readonly MethodInfo s_WithTopLevelBinderFlags;
    static readonly object s_BinderFlags;

    static RoslynAccess()
    {
        var asm = typeof(CSharpCompilation).Assembly;
        var flagsType = asm.GetType("Microsoft.CodeAnalysis.CSharp.BinderFlags", throwOnError: true);
        // 另加 SuppressObsoleteChecks：类型内部可以用自己标了 [Obsolete(error: true)] 的成员，挪到补丁类里就成了编译错误
        var flags = Convert.ToUInt64(Enum.Parse(flagsType, "IgnoreAccessibility")) | Convert.ToUInt64(Enum.Parse(flagsType, "SuppressObsoleteChecks"));
        s_BinderFlags = Enum.ToObject(flagsType, flags);
        s_WithTopLevelBinderFlags = typeof(CSharpCompilationOptions).GetMethod("WithTopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic)
                                    ?? throw new MissingMethodException("CSharpCompilationOptions.WithTopLevelBinderFlags");
    }

    /// <summary>
    /// 当前源码的完整编译：和 Unity 的编译一样，只做语义分析，不 emit。
    /// 导入全部元数据：要在原 dll 里找 private 成员做对应，否则 private 字段、方法都会被当成新增。
    /// </summary>
    public static CSharpCompilationOptions CreateSourceOptions(bool allowUnsafe)
    {
        return new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, concurrentBuild: true,
            metadataImportOptions: MetadataImportOptions.All, nullableContextOptions: NullableContextOptions.Disable);
    }

    /// <summary>补丁编译：能访问原 dll 的非公开成员，总是开 unsafe（调用桩和分发函数用函数指针）。</summary>
    public static CSharpCompilationOptions CreatePatchOptions()
    {
        var options = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true,
                concurrentBuild: true,
                metadataImportOptions: MetadataImportOptions.All,
                nullableContextOptions: NullableContextOptions.Disable)
            .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
            {
                ["CS0108"] = ReportDiagnostic.Suppress,
                ["CS0162"] = ReportDiagnostic.Suppress,
                ["CS0168"] = ReportDiagnostic.Suppress,
                ["CS0219"] = ReportDiagnostic.Suppress,
                ["CS0414"] = ReportDiagnostic.Suppress,
                ["CS0618"] = ReportDiagnostic.Suppress,
                ["CS0649"] = ReportDiagnostic.Suppress,
                ["CS1701"] = ReportDiagnostic.Suppress,
                ["CS1702"] = ReportDiagnostic.Suppress,
            });
        return (CSharpCompilationOptions)s_WithTopLevelBinderFlags.Invoke(options, new[] { s_BinderFlags });
    }
}
