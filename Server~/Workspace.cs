using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Air.HotReload.Server;

public sealed class AssemblyModel
{
    public AssemblyConfig Config;
    public string OutputPath;
    public string[] SourceFiles;
    public string[] References;
    public CSharpParseOptions ParseOptions;
    public bool AllowUnsafe;
    public string Name => Config.name;
}

/// <summary>
/// 进 Play 时的源码快照（baseline）= 当前已加载 dll 的源码。所有补丁都相对它累计生成。
/// </summary>
public sealed class Workspace
{
    readonly ServerConfig _config;
    readonly Dictionary<string, AssemblyModel> _fileToAsm = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _baseline = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, MetadataReference> _refs = new(StringComparer.OrdinalIgnoreCase);

    public readonly List<AssemblyModel> Assemblies = new();
    public string ProjectRoot { get; }
    public string RuntimeDll { get; }

    public Workspace(ServerConfig config)
    {
        _config = config;
        ProjectRoot = Path.GetFullPath(config.projectRoot);
        RuntimeDll = FullPath(config.runtimeDll);

        foreach (var a in config.assemblies)
        {
            var model = new AssemblyModel
            {
                Config = a,
                OutputPath = FullPath(a.outputPath),
                SourceFiles = a.sourceFiles.Select(FullPath).ToArray(),
                References = a.references.Select(FullPath).ToArray(),
                AllowUnsafe = a.allowUnsafe,
                ParseOptions = new CSharpParseOptions(ParseLangVersion(a.langVersion), DocumentationMode.None, SourceCodeKind.Regular, a.defines),
            };
            Assemblies.Add(model);
            foreach (var f in model.SourceFiles) _fileToAsm[f] = model;
        }
    }

    public string FullPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var full = Path.IsPathRooted(path) ? path : Path.Combine(ProjectRoot, path);
        return Path.GetFullPath(full);
    }

    static LanguageVersion ParseLangVersion(string v)
    {
        return LanguageVersionFacts.TryParse(v, out var lv) ? lv : LanguageVersion.CSharp9;
    }

    /// <summary>
    /// 读取全部源码作为 baseline。比所属 dll 新的文件可能改了还没编译（关了 Auto Refresh），不进 baseline，
    /// 返回给调用方按“已改动”处理；只是保存过、内容没变的文件会多出一个等价补丁，无害。
    /// </summary>
    public List<string> SnapshotBaseline()
    {
        var all = _fileToAsm.Keys.ToArray();
        var texts = new string[all.Length];
        var stale = new bool[all.Length];
        Parallel.For(0, all.Length, i =>
        {
            try
            {
                var dll = _fileToAsm[all[i]].OutputPath;
                stale[i] = File.Exists(dll) && File.GetLastWriteTimeUtc(all[i]) > File.GetLastWriteTimeUtc(dll);
                texts[i] = File.ReadAllText(all[i]);
            }
            catch (IOException) { texts[i] = null; }
        });
        var staleFiles = new List<string>();
        for (var i = 0; i < all.Length; i++)
        {
            if (texts[i] == null) continue;
            if (stale[i]) staleFiles.Add(all[i]);
            else _baseline[all[i]] = texts[i];
        }
        return staleFiles;
    }

    public int BaselineCount => _baseline.Count;

    public AssemblyModel FindAssembly(string file) => _fileToAsm.TryGetValue(file, out var a) ? a : null;

    public string GetBaseline(string file) => _baseline.TryGetValue(file, out var t) ? t : null;

    public bool IsSameAsBaseline(string file, string text) => _baseline.TryGetValue(file, out var t) && t == text;

    public MetadataReference GetReference(string path)
    {
        return _refs.GetOrAdd(path, p => MetadataReference.CreateFromFile(p));
    }

    public IEnumerable<string> RootsToWatch()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in _fileToAsm.Keys)
        {
            if (file.StartsWith(ProjectRoot, StringComparison.OrdinalIgnoreCase))
            {
                var rel = file.Substring(ProjectRoot.Length).TrimStart('\\', '/');
                var top = rel.Split('\\', '/')[0];
                roots.Add(Path.Combine(ProjectRoot, top));
            }
            else
            {
                roots.Add(FindPackageRoot(file) ?? Path.GetDirectoryName(file));
            }
        }

        // 去掉被其他根包含的目录，避免重复事件
        var list = roots.OrderBy(r => r.Length).ToList();
        var result = new List<string>();
        foreach (var r in list)
        {
            if (!result.Any(p => r.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))) result.Add(r);
        }
        return result;
    }

    static string FindPackageRoot(string file)
    {
        var dir = Path.GetDirectoryName(file);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "package.json"))) return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    /// <summary>同程序集里声明了这些 partial 类型的其他文件（按 baseline 文本粗筛后解析确认）。</summary>
    public IEnumerable<string> FindPartialSiblings(AssemblyModel asm, string file, IReadOnlyCollection<string> partialTypeNames)
    {
        if (partialTypeNames.Count == 0) yield break;

        var patterns = partialTypeNames
            .Select(n => new Regex(@"\bpartial\s+(?:\w+\s+)*?(?:class|struct|interface|record)\s+" + Regex.Escape(n) + @"\b", RegexOptions.Compiled))
            .ToArray();
        foreach (var other in asm.SourceFiles)
        {
            if (string.Equals(other, file, StringComparison.OrdinalIgnoreCase)) continue;
            var text = GetBaseline(other);
            if (text == null) continue;
            if (!partialTypeNames.Any(n => text.Contains(n, StringComparison.Ordinal))) continue;
            if (patterns.Any(p => p.IsMatch(text))) yield return other;
        }
    }
}
