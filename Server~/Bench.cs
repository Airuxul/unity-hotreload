using System.Diagnostics;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Air.HotReload.Server;

/// <summary>
/// 耗时测量：AirHotReload.Server &lt;config.json&gt; --bench &lt;次数&gt; [--one] [--warm] &lt;file...&gt;
/// 同一进程连续出补丁，打印分段耗时。baseline 换成假的，让文件看起来被改过：
/// 默认全部成员算作改动；--one 只改第一个有方法体的方法；--warm 先预热最大的程序集。
/// </summary>
static class Bench
{
    public static int Run(ProjectModel project, BaselineStore baseline, PatchPipeline pipeline, string[] args, long startupMs)
    {
        var count = int.Parse(args[0]);
        var flags = args.Skip(1).TakeWhile(a => a.StartsWith("--")).ToHashSet();
        var files = args.Skip(1 + flags.Count).Select(Path.GetFullPath).ToArray();
        var asm = project.FindOrInferAssembly(files[0]);
        if (asm == null)
        {
            Console.WriteLine("找不到所属程序集：" + files[0]);
            return 1;
        }

        foreach (var f in files) baseline.Override(f, flags.Contains("--one") ? WithOneMethodChanged(File.ReadAllText(f)) : "");
        Console.WriteLine($"startup {startupMs}ms");

        if (flags.Contains("--warm"))
        {
            var sw = Stopwatch.StartNew();
            pipeline.Warmup();
            Console.WriteLine($"warmup {sw.ElapsedMilliseconds}ms");
        }

        for (var i = 0; i < count; i++)
        {
            var r = pipeline.Build(asm, files);
            Console.WriteLine($"#{r.Id} ok={r.Ok} empty={r.Empty} methods={r.Methods} newTypes={r.NewTypes} total {r.Ms}ms | {r.Timings} {string.Join(" ", r.Errors.Take(3))}");
            foreach (var w in r.DistinctNotices().Take(5)) Console.WriteLine("  warn " + w);
        }
        Console.WriteLine($"memory {Environment.WorkingSet / (1024 * 1024)} MB");
        return 0;
    }

    // 在第一个有方法体的方法里多插一个空语句，作为假 baseline：只有这个方法和当前源码不同
    static string WithOneMethodChanged(string text)
    {
        var body = CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes()
            .OfType<MethodDeclarationSyntax>().First(m => m.Body != null).Body;
        return text.Insert(body.OpenBraceToken.Span.End, " ; ");
    }
}
