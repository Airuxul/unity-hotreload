using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 服务端扩展点。实现类放在独立 dll 里（引用 AirHotReload.Server.dll），config.rewriterPlugins 列出路径，服务启动时加载。
/// </summary>
public interface IPatchRewriter
{
    /// <summary>越小越先执行。</summary>
    int Order { get; }

    /// <summary>语义分析前对当前源码的改写，例如去掉自定义宏块。返回原树表示不改。</summary>
    SyntaxTree PreProcess(PatchContext context, SyntaxTree current);

    /// <summary>补丁源码生成后、编译前的改写。返回原节点表示不改。</summary>
    CompilationUnitSyntax PostProcess(PatchContext context, CompilationUnitSyntax patch);
}

public sealed class PatchContext
{
    public string AssemblyName { get; init; }
    public int PatchId { get; init; }
    public IReadOnlyList<string> Files { get; init; }
    public List<string> Warnings { get; } = new();
}

public static class RewriterPlugins
{
    public static List<IPatchRewriter> Load(IEnumerable<string> paths, Action<string> log)
    {
        var list = new List<IPatchRewriter>();
        foreach (var path in paths ?? Array.Empty<string>())
        {
            try
            {
                var asm = Assembly.LoadFrom(path);
                foreach (var t in asm.GetTypes())
                {
                    if (t.IsAbstract || !typeof(IPatchRewriter).IsAssignableFrom(t)) continue;
                    list.Add((IPatchRewriter)Activator.CreateInstance(t));
                }
            }
            catch (Exception e)
            {
                log($"加载改写插件失败 {path}: {e.Message}");
            }
        }
        list.Sort((a, b) => a.Order.CompareTo(b.Order));
        return list;
    }
}
