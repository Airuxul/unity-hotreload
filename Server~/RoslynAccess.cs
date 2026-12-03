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
    static readonly object s_IgnoreAccessibility;

    static RoslynAccess()
    {
        var asm = typeof(CSharpCompilation).Assembly;
        var flagsType = asm.GetType("Microsoft.CodeAnalysis.CSharp.BinderFlags", throwOnError: true);
        s_IgnoreAccessibility = Enum.Parse(flagsType, "IgnoreAccessibility");
        s_WithTopLevelBinderFlags = typeof(CSharpCompilationOptions).GetMethod("WithTopLevelBinderFlags", BindingFlags.Instance | BindingFlags.NonPublic)
                                    ?? throw new MissingMethodException("CSharpCompilationOptions.WithTopLevelBinderFlags");
    }

    public static CSharpCompilationOptions CreateOptions(bool allowUnsafe)
    {
        var options = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: allowUnsafe,
                concurrentBuild: true,
                metadataImportOptions: MetadataImportOptions.All,
                nullableContextOptions: NullableContextOptions.Disable)
            .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
            {
                ["CS0436"] = ReportDiagnostic.Suppress, // 源码类型与引用 dll 冲突
                ["CS0108"] = ReportDiagnostic.Suppress,
                ["CS0114"] = ReportDiagnostic.Suppress,
                ["CS0162"] = ReportDiagnostic.Suppress,
                ["CS0168"] = ReportDiagnostic.Suppress,
                ["CS0219"] = ReportDiagnostic.Suppress,
                ["CS0414"] = ReportDiagnostic.Suppress,
                ["CS0618"] = ReportDiagnostic.Suppress,
                ["CS0649"] = ReportDiagnostic.Suppress,
                ["CS1701"] = ReportDiagnostic.Suppress,
                ["CS1702"] = ReportDiagnostic.Suppress,
            });
        return (CSharpCompilationOptions)s_WithTopLevelBinderFlags.Invoke(options, new[] { s_IgnoreAccessibility });
    }
}
