using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Air.HotReload.Server;

/// <summary>文件的修改时间 + 大小。缓存与 baseline 都按它判断文件变没变，不留文本。</summary>
readonly record struct FileStamp(long Ticks, long Length)
{
    /// <summary>文件不存在或读不了返回 null。</summary>
    public static FileStamp? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>读文件文本，写入中被占用时重试几次。读不了返回 null。</summary>
    public static string ReadText(string path)
    {
        var bytes = ReadBytes(path);
        return bytes == null ? null : Decode(bytes);
    }

    /// <summary>按 BOM 识别编码，没有 BOM 当 UTF-8（与 File.ReadAllText 一致）。</summary>
    public static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    /// <summary>读文件原始字节，写入中被占用时重试几次。读不了返回 null。</summary>
    public static byte[] ReadBytes(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }
}

sealed class AssemblyModel
{
    public AirHRAssemblyConfig Config;
    public string OutputPath;
    public string[] SourceFiles;
    public string[] References;
    public CSharpParseOptions ParseOptions;
    public bool AllowUnsafe;

    /// <summary>按排除配置不进内存编译的源文件。</summary>
    public HashSet<string> ExcludedFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Library 下这个程序集的缓存目录。</summary>
    public string CacheDir;

    /// <summary>骨架缓存的整体键：宏、语言版本、改写插件变了缓存全部作废。</summary>
    public string CacheKey;

    public string Name => Config.name;
}

/// <summary>
/// 程序集与源文件清单（每次 Unity 编译完由 sync 更新），Play 中新建文件的归属推断，以及排除配置。
/// </summary>
sealed class ProjectModel
{
    readonly Dictionary<string, AssemblyModel> _fileToAsm = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AssemblyModel> _dirToAsm = new(StringComparer.OrdinalIgnoreCase);

    public readonly List<AssemblyModel> Assemblies = new();
    public string ProjectRoot { get; }
    public string RuntimeDll { get; private set; }
    public string OutputDir { get; private set; }
    public string CacheDir { get; private set; }
    public string SessionId { get; private set; }
    public AirHRServerConfig Config { get; private set; }

    public ProjectModel(AirHRServerConfig config)
    {
        ProjectRoot = Path.GetFullPath(config.projectRoot);
        Reload(config);
    }

    /// <summary>换成新的程序集清单。同名程序集沿用原来的 AssemblyModel 对象。</summary>
    public void Reload(AirHRServerConfig config)
    {
        Config = config;
        RuntimeDll = FullPath(config.runtimeDll);
        OutputDir = FullPath(config.outputDir);
        CacheDir = FullPath(string.IsNullOrEmpty(config.cacheDir) ? "Library/AirHotReload/Cache" : config.cacheDir);
        SessionId = config.sessionId;
        var exclude = Glob(config.exclude);
        var plugins = string.Join("|", (config.rewriterPlugins ?? Array.Empty<string>()).Select(p => p + "@" + (File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks : 0)));

        var old = Assemblies.ToDictionary(a => a.Name);
        Assemblies.Clear();
        _fileToAsm.Clear();
        _dirToAsm.Clear();
        foreach (var a in config.assemblies)
        {
            var model = old.TryGetValue(a.name, out var m) ? m : new AssemblyModel();
            model.Config = a;
            model.OutputPath = FullPath(a.outputPath);
            model.SourceFiles = a.sourceFiles.Select(FullPath).ToArray();
            model.References = a.references.Select(FullPath).ToArray();
            model.AllowUnsafe = a.allowUnsafe;
            model.ParseOptions = new CSharpParseOptions(ParseLangVersion(a.langVersion), DocumentationMode.None, SourceCodeKind.Regular, a.defines);
            model.ExcludedFiles = exclude == null ? new(StringComparer.OrdinalIgnoreCase) : model.SourceFiles.Where(f => exclude.IsMatch(Relative(f))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            model.CacheDir = Path.Combine(CacheDir, a.name);
            model.CacheKey = $"v1|{a.langVersion}|{string.Join(";", a.defines.OrderBy(d => d, StringComparer.Ordinal))}|{plugins}";
            Assemblies.Add(model);
            foreach (var f in model.SourceFiles)
            {
                _fileToAsm[f] = model;
                _dirToAsm.TryAdd(Path.GetDirectoryName(f), model);
            }
        }
    }

    public string FullPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var full = Path.IsPathRooted(path) ? path : Path.Combine(ProjectRoot, path);
        return Path.GetFullPath(full);
    }

    string Relative(string full)
    {
        var rel = full.StartsWith(ProjectRoot, StringComparison.OrdinalIgnoreCase) ? full.Substring(ProjectRoot.Length).TrimStart('\\', '/') : full;
        return rel.Replace('\\', '/');
    }

    /// <summary>glob 转正则：** 跨目录，* 和 ? 不跨。不分大小写。没有规则返回 null。</summary>
    static Regex Glob(string[] patterns)
    {
        var list = (patterns ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count == 0) return null;
        var parts = list.Select(p =>
        {
            var sb = new StringBuilder("^");
            var s = p.Trim().Replace('\\', '/');
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] == '*' && i + 1 < s.Length && s[i + 1] == '*')
                {
                    sb.Append(".*");
                    i++;
                    if (i + 1 < s.Length && s[i + 1] == '/') i++;
                }
                else if (s[i] == '*') sb.Append("[^/]*");
                else if (s[i] == '?') sb.Append("[^/]");
                else sb.Append(Regex.Escape(s[i].ToString()));
            }
            return sb.Append('$').ToString();
        });
        return new Regex(string.Join("|", parts), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    static LanguageVersion ParseLangVersion(string v)
    {
        return LanguageVersionFacts.TryParse(v, out var lv) ? lv : LanguageVersion.CSharp9;
    }

    public AssemblyModel FindAssembly(string file) => _fileToAsm.TryGetValue(file, out var a) ? a : null;

    static readonly Regex s_AsmdefName = new("\"name\"\\s*:\\s*\"([^\"]+)\"");

    /// <summary>
    /// Play 中新建的文件不在 Unity 给的源文件列表里：往上找，先遇到 .asmdef 就按它的 name，
    /// 先遇到已知源文件所在的目录就跟它同程序集。找不到返回 null。
    /// </summary>
    public AssemblyModel FindOrInferAssembly(string file)
    {
        var known = FindAssembly(file);
        if (known != null || !File.Exists(file)) return known;

        for (var dir = Path.GetDirectoryName(file); dir != null; dir = Path.GetDirectoryName(dir))
        {
            var asmdef = Directory.EnumerateFiles(dir, "*.asmdef").FirstOrDefault();
            if (asmdef != null)
            {
                var name = s_AsmdefName.Match(File.ReadAllText(asmdef)).Groups[1].Value;
                known = Assemblies.FirstOrDefault(a => a.Name == name);
                break;
            }
            if (Directory.EnumerateFiles(dir, "*.asmref").Any()) break;
            if (_dirToAsm.TryGetValue(dir, out known)) break;
            if (string.Equals(dir, ProjectRoot, StringComparison.OrdinalIgnoreCase)) break;
        }
        if (known != null) _fileToAsm[file] = known;
        return known;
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
}
