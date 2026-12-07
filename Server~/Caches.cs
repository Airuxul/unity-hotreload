using System.IO.Compression;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Air.HotReload.Server;

/// <summary>dll 引用按修改时间缓存：Unity 重新编译后拿到新的，没变就是同一个对象。退出 Play 时清掉（占几十 MB）。</summary>
sealed class ReferenceCache
{
    readonly Dictionary<string, (DateTime stamp, MetadataReference reference)> _refs = new(StringComparer.OrdinalIgnoreCase);

    public MetadataReference Get(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        lock (_refs)
        {
            if (_refs.TryGetValue(path, out var cached) && cached.stamp == stamp) return cached.reference;
            var reference = MetadataReference.CreateFromFile(path);
            _refs[path] = (stamp, reference);
            return reference;
        }
    }

    public void Clear()
    {
        lock (_refs) _refs.Clear();
    }
}

sealed class SkeletonEntry
{
    public string Path;
    public FileStamp Stamp;
    public string Text;

    /// <summary>文件里 partial 类型的全名，排除检查用。</summary>
    public string[] Partials;
}

/// <summary>
/// 骨架缓存：Library/AirHotReload/Cache/&lt;程序集&gt;/skeleton.bin，按文件的修改时间 + 大小判断是否过期，
/// 宏 / 语言版本 / 改写插件变了整份作废。内存里不留，用时读盘（Game 约 9 MB，几十毫秒）。
/// </summary>
sealed class SkeletonCache
{
    const string k_Magic = "AirHRSkeleton2";

    readonly List<IPatchRewriter> _plugins;

    public SkeletonCache(List<IPatchRewriter> plugins)
    {
        _plugins = plugins;
    }

    static string FilePath(AssemblyModel asm) => Path.Combine(asm.CacheDir, "skeleton.bin");

    /// <summary>读缓存，过期和缺失的现场生成，有变化就写回。返回全部现存源文件的骨架与重新生成的个数。</summary>
    public (List<SkeletonEntry> entries, int regenerated) Refresh(AssemblyModel asm)
    {
        var cached = Load(asm);
        var files = asm.SourceFiles;
        var result = new SkeletonEntry[files.Length];
        var regenerated = 0;
        Parallel.For(0, files.Length, ParallelOptions, i =>
        {
            var stamp = FileStamp.Of(files[i]);
            if (stamp == null) return;
            if (cached.TryGetValue(files[i], out var e) && e.Stamp == stamp.Value)
            {
                result[i] = e;
                return;
            }
            var text = FileStamp.ReadText(files[i]);
            if (text == null) return;
            result[i] = Make(asm, files[i], stamp.Value, text);
            Interlocked.Increment(ref regenerated);
        });

        var entries = result.Where(e => e != null).ToList();
        if (regenerated > 0 || entries.Count != cached.Count) Save(asm, entries);
        return (entries, regenerated);
    }

    ParallelOptions ParallelOptions => new() { MaxDegreeOfParallelism = _plugins.Count == 0 ? -1 : 1 };

    /// <summary>当前源码（经改写插件预处理）的骨架。</summary>
    public SkeletonEntry Make(AssemblyModel asm, string path, FileStamp stamp, string text)
    {
        var tree = Parse(asm, path, text, new PatchContext { AssemblyName = asm.Name, PatchId = 0, Files = Array.Empty<string>() });
        return new SkeletonEntry { Path = path, Stamp = stamp, Text = Skeleton.Make(tree), Partials = Skeleton.PartialTypeNames(tree.GetRoot()) };
    }

    public SyntaxTree Parse(AssemblyModel asm, string path, string text, PatchContext context)
    {
        var tree = CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8), asm.ParseOptions, path);
        foreach (var p in _plugins) tree = p.PreProcess(context, tree) ?? tree;
        return tree;
    }

    static Dictionary<string, SkeletonEntry> Load(AssemblyModel asm)
    {
        var map = new Dictionary<string, SkeletonEntry>(StringComparer.OrdinalIgnoreCase);
        var path = FilePath(asm);
        if (!File.Exists(path)) return map;
        try
        {
            using var r = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 16), Encoding.UTF8);
            if (r.ReadString() != k_Magic || r.ReadString() != asm.CacheKey) return map;
            var count = r.ReadInt32();
            for (var i = 0; i < count; i++)
            {
                var e = new SkeletonEntry { Path = r.ReadString(), Stamp = new FileStamp(r.ReadInt64(), r.ReadInt64()), Text = r.ReadString() };
                e.Partials = new string[r.ReadInt32()];
                for (var j = 0; j < e.Partials.Length; j++) e.Partials[j] = r.ReadString();
                map[e.Path] = e;
            }
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or FormatException)
        {
            map.Clear();
        }
        return map;
    }

    static void Save(AssemblyModel asm, List<SkeletonEntry> entries)
    {
        Directory.CreateDirectory(asm.CacheDir);
        var path = FilePath(asm);
        var tmp = path + ".tmp";
        using (var w = new BinaryWriter(new BufferedStream(File.Create(tmp), 1 << 16), Encoding.UTF8))
        {
            w.Write(k_Magic);
            w.Write(asm.CacheKey);
            w.Write(entries.Count);
            foreach (var e in entries)
            {
                w.Write(e.Path);
                w.Write(e.Stamp.Ticks);
                w.Write(e.Stamp.Length);
                w.Write(e.Text);
                w.Write(e.Partials.Length);
                foreach (var p in e.Partials) w.Write(p);
            }
        }
        File.Move(tmp, path, true);
    }
}

/// <summary>dll 旁 portable pdb 记录的一个源文件哈希（编译时读到的原始字节）。</summary>
readonly struct SourceHash
{
    static readonly Guid s_Sha1 = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");
    static readonly Guid s_Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");

    public readonly Guid Algorithm;
    public readonly byte[] Hash;

    SourceHash(Guid algorithm, byte[] hash)
    {
        Algorithm = algorithm;
        Hash = hash;
    }

    public bool Matches(byte[] content)
    {
        var got = Algorithm == s_Sha256 ? SHA256.HashData(content) : Algorithm == s_Sha1 ? SHA1.HashData(content) : null;
        return got != null && got.AsSpan().SequenceEqual(Hash);
    }

    /// <summary>源文件全路径 → 哈希。pdb 里工程内包的路径是相对工程根目录的（.\Packages\...）。没有 pdb 返回空表。</summary>
    public static Dictionary<string, SourceHash> Read(string pdbPath, string projectRoot)
    {
        var result = new Dictionary<string, SourceHash>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(pdbPath)) return result;
        using var fs = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var provider = MetadataReaderProvider.FromPortablePdbStream(fs);
        var reader = provider.GetMetadataReader();
        foreach (var handle in reader.Documents)
        {
            var doc = reader.GetDocument(handle);
            var path = Path.GetFullPath(Path.Combine(projectRoot, reader.GetString(doc.Name)));
            result[path] = new SourceHash(reader.GetGuid(doc.HashAlgorithm), reader.GetBlobBytes(doc.Hash));
        }
        return result;
    }
}

/// <summary>
/// baseline = 当前加载的 dll 编译时的源码。每次 sync 把变了的文件 Brotli 压缩写进
/// Library/AirHotReload/Cache/&lt;程序集&gt;/baseline.bin，内存只留索引，用到哪个文件解压哪个。
/// 文件内容和 dll 一致与否看 pdb 里的源文件哈希：一致才收进 baseline；改了没编译的保留上次一致的版本；
/// 从没对上过的（编译后才新建的文件）不在 baseline 里，进 Play 时当作已改动。
/// </summary>
sealed class BaselineStore
{
    const string k_Magic = "AirHRBaseline2";

    sealed class Entry
    {
        /// <summary>收进 baseline 时磁盘文件的修改时间 + 大小。</summary>
        public FileStamp Stamp;

        /// <summary>这份内容在 pdb 里的哈希。</summary>
        public byte[] Hash;

        public long Offset;
        public int Length;
    }

    sealed class Index
    {
        public string File;
        public readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    }

    readonly string _projectRoot;
    readonly Dictionary<string, Index> _indexes = new();
    readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, SyntaxNode>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public BaselineStore(string projectRoot)
    {
        _projectRoot = projectRoot;
    }

    /// <summary>对齐 dll：和 pdb 哈希一致的文件收进 baseline，没变的原样拷贝。返回变动的文件数。</summary>
    public int Update(AssemblyModel asm)
    {
        var old = IndexOf(asm);
        var hashes = SourceHash.Read(Path.ChangeExtension(asm.OutputPath, ".pdb"), _projectRoot);
        var files = asm.SourceFiles;
        var kept = new Entry[files.Length];
        var made = new Entry[files.Length];
        var blobs = new byte[files.Length][];
        Parallel.For(0, files.Length, i =>
        {
            if (!hashes.TryGetValue(files[i], out var pdb)) return;
            old.Entries.TryGetValue(files[i], out var e);
            var known = e != null && e.Hash.AsSpan().SequenceEqual(pdb.Hash);
            var stamp = FileStamp.Of(files[i]);
            if (stamp == null) return;
            // 修改时间 + 大小没变就是收录时那份内容，不用重读
            if (known && e.Stamp == stamp.Value)
            {
                kept[i] = e;
                return;
            }
            var bytes = FileStamp.ReadBytes(files[i]);
            if (bytes != null && pdb.Matches(bytes))
            {
                made[i] = new Entry { Stamp = stamp.Value, Hash = pdb.Hash };
                blobs[i] = Compress(FileStamp.Decode(bytes));
            }
            else if (known)
            {
                // 改了没编译：留着上次和 dll 一致的版本
                kept[i] = e;
            }
        });
        var keptCount = kept.Count(e => e != null);
        var madeCount = made.Count(e => e != null);
        if (madeCount == 0 && keptCount == old.Entries.Count && File.Exists(old.File)) return 0;

        Directory.CreateDirectory(asm.CacheDir);
        var index = new Index { File = old.File };
        var tmp = old.File + ".tmp";
        using (var src = File.Exists(old.File) ? File.OpenRead(old.File) : null)
        using (var w = new BinaryWriter(new BufferedStream(File.Create(tmp), 1 << 16), Encoding.UTF8))
        {
            w.Write(k_Magic);
            for (var i = 0; i < files.Length; i++)
            {
                var e = kept[i] ?? made[i];
                if (e == null) continue;
                var blob = blobs[i];
                if (kept[i] != null)
                {
                    blob = new byte[e.Length];
                    src!.Seek(e.Offset, SeekOrigin.Begin);
                    src.ReadExactly(blob);
                }
                w.Write(files[i]);
                w.Write(e.Stamp.Ticks);
                w.Write(e.Stamp.Length);
                w.Write((byte)e.Hash.Length);
                w.Write(e.Hash);
                w.Write(blob.Length);
                w.Flush();
                index.Entries[files[i]] = new Entry { Stamp = e.Stamp, Hash = e.Hash, Offset = w.BaseStream.Position, Length = blob.Length };
                w.Write(blob);
            }
        }
        File.Move(tmp, old.File, true);
        _indexes[asm.Name] = index;
        lock (_keys) _keys.Clear();
        return madeCount + old.Entries.Count - keptCount;
    }

    Index IndexOf(AssemblyModel asm)
    {
        if (_indexes.TryGetValue(asm.Name, out var index)) return index;
        index = new Index { File = Path.Combine(asm.CacheDir, "baseline.bin") };
        if (File.Exists(index.File))
        {
            try
            {
                using var r = new BinaryReader(new BufferedStream(File.OpenRead(index.File), 1 << 16), Encoding.UTF8);
                if (r.ReadString() == k_Magic)
                {
                    while (r.BaseStream.Position < r.BaseStream.Length)
                    {
                        var path = r.ReadString();
                        var e = new Entry { Stamp = new FileStamp(r.ReadInt64(), r.ReadInt64()) };
                        e.Hash = r.ReadBytes(r.ReadByte());
                        e.Length = r.ReadInt32();
                        e.Offset = r.BaseStream.Position;
                        r.BaseStream.Seek(e.Length, SeekOrigin.Current);
                        index.Entries[path] = e;
                    }
                }
            }
            catch (Exception e) when (e is IOException or EndOfStreamException or FormatException)
            {
                index.Entries.Clear();
            }
        }
        _indexes[asm.Name] = index;
        return index;
    }

    static byte[] Compress(string text)
    {
        using var ms = new MemoryStream();
        using (var z = new BrotliStream(ms, CompressionLevel.Fastest, true)) z.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }

    /// <summary>baseline 文本；不在 baseline 里返回 null。</summary>
    public string Get(AssemblyModel asm, string file)
    {
        lock (_overrides)
        {
            if (_overrides.TryGetValue(file, out var text)) return text;
        }
        var index = asm == null ? null : IndexOf(asm);
        if (index == null || !index.Entries.TryGetValue(file, out var e)) return null;
        var buf = new byte[e.Length];
        using (var fs = new FileStream(index.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096))
        {
            fs.Seek(e.Offset, SeekOrigin.Begin);
            fs.ReadExactly(buf);
        }
        using var z = new BrotliStream(new MemoryStream(buf), CompressionMode.Decompress);
        return new StreamReader(z, Encoding.UTF8).ReadToEnd();
    }

    /// <summary>文件和 baseline 一样：修改时间 + 大小一致直接算一样，否则比内容（只保存没改、改了又改回都算一样）。</summary>
    public bool IsSame(AssemblyModel asm, string file)
    {
        lock (_overrides)
        {
            if (_overrides.TryGetValue(file, out var o)) return o == FileStamp.ReadText(file);
        }
        if (!IndexOf(asm).Entries.TryGetValue(file, out var e)) return false;
        var stamp = FileStamp.Of(file);
        if (stamp == null) return false;
        if (stamp.Value == e.Stamp) return true;
        var text = FileStamp.ReadText(file);
        return text != null && text == Get(asm, file);
    }

    /// <summary>进 Play 时要当作已改动的文件：不在 baseline 里，或和 baseline 的修改时间 / 大小不一致（内容一样的在 Process 里跳过）。</summary>
    public List<string> Changed(AssemblyModel asm)
    {
        var index = IndexOf(asm);
        var files = asm.SourceFiles;
        var changed = new bool[files.Length];
        Parallel.For(0, files.Length, i =>
        {
            var stamp = FileStamp.Of(files[i]);
            changed[i] = stamp != null && (!index.Entries.TryGetValue(files[i], out var e) || e.Stamp != stamp.Value);
        });
        return files.Where((f, i) => changed[i]).ToList();
    }

    public int Count(AssemblyModel asm) => IndexOf(asm).Entries.Count;

    /// <summary>调试用：把某个文件的 baseline 换成给定文本（--bench 用它伪造改动）。</summary>
    public void Override(string file, string text)
    {
        lock (_overrides) _overrides[file] = text;
        lock (_keys) _keys.Remove(file);
    }

    /// <summary>baseline 的成员 key 表，一次 Play 内按文件缓存。</summary>
    public Dictionary<string, SyntaxNode> Keys(AssemblyModel asm, string file, CSharpParseOptions options)
    {
        lock (_keys)
        {
            if (_keys.TryGetValue(file, out var keys)) return keys;
        }
        var text = Get(asm, file);
        var result = text == null ? new Dictionary<string, SyntaxNode>() : MemberKeys.Collect(CSharpSyntaxTree.ParseText(text, options, file).GetRoot());
        lock (_keys) _keys[file] = result;
        return result;
    }

    /// <summary>退出 Play：成员 key 表连着 baseline 的语法树，放掉。</summary>
    public void ReleaseKeys()
    {
        lock (_keys) _keys.Clear();
    }
}
