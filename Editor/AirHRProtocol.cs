using System;

// 字段由 JSON 反序列化赋值
#pragma warning disable 0649

// Unity 编辑器与服务端共用这一份源码：服务端 csproj 以 <Compile Include> 链接，两边字段天然一致。
// 只能用两边都有的 API（C# 9、不引用 UnityEngine）；Unity 侧 JsonUtility 只认 public 字段，服务端 System.Text.Json 开了 IncludeFields。
namespace Air.HotReload
{
    static class AirHRProtocol
    {
        /// <summary>消息格式有不兼容的改动就加一。hello 带上它，服务端不认就断开。</summary>
        public const int Version = 2;
    }

    /// <summary>Unity → 服务端的命令。</summary>
    static class AirHRCommands
    {
        public const string Hello = "hello";
        public const string Sync = "sync";
        public const string Begin = "begin";
        public const string End = "end";
        public const string Exit = "exit";
    }

    /// <summary>服务端 → Unity 的消息类型。</summary>
    static class AirHRMessages
    {
        public const string Ready = "ready";
        public const string Synced = "synced";
        public const string Warm = "warm";
        public const string Begun = "begun";
        public const string Log = "log";
        public const string Compiling = "compiling";
        public const string Patch = "patch";
        public const string Empty = "empty";

        /// <summary>改到的文件都热更不了（如排除的文件），没有出补丁，只带告警。</summary>
        public const string Skipped = "skipped";
        public const string Error = "error";
        public const string Fatal = "fatal";
    }

    /// <summary>告警种类：Unity 侧按种类决定怎么提示。</summary>
    public static class AirHRNoticeKinds
    {
        /// <summary>这处改动热更不了，全量编译后生效。</summary>
        public const string NeedsRecompile = "needsRecompile";

        /// <summary>改了排除热更的文件，全量编译后生效。</summary>
        public const string Excluded = "excluded";

        /// <summary>改写插件报的。</summary>
        public const string Plugin = "plugin";
    }

    /// <summary>一条没生效的改动及原因。补丁回调（AirHRPatchInfo.Notices）里也用它，所以是 public。</summary>
    [Serializable]
    public sealed class AirHRNotice
    {
        public string kind;

        /// <summary>文件名（不含目录），可能为空。</summary>
        public string file;

        /// <summary>从 1 开始，0 表示不对应具体行。</summary>
        public int line;

        public string message;

        public override string ToString() => string.IsNullOrEmpty(file) ? message : line > 0 ? $"{file}({line}): {message}" : $"{file}：{message}";
    }

    [Serializable]
    sealed class AirHRServerConfig
    {
        public int parentPid;
        public string projectRoot;

        /// <summary>补丁与日志输出目录（Temp 下，按服务会话区分）。</summary>
        public string outputDir;

        /// <summary>跨会话保留的缓存目录（Library 下）：骨架、baseline、排除文件的元数据程序集。</summary>
        public string cacheDir;

        public string runtimeDll;
        public string sessionId;
        public bool verbose;
        public AirHRAssemblyConfig[] assemblies = Array.Empty<AirHRAssemblyConfig>();
        public string[] rewriterPlugins = Array.Empty<string>();

        /// <summary>不参与热更的源文件（相对工程根目录的 glob，** 跨目录）：编成元数据程序集，不进内存里的编译。</summary>
        public string[] exclude = Array.Empty<string>();

        /// <summary>额外当作 Unity 消息的方法名：新增这些方法时提示 Unity 不会调用。</summary>
        public string[] unityMessages = Array.Empty<string>();

        /// <summary>连接口令：Unity 连上后第一行必须带上它，否则断开。</summary>
        public string token;

        /// <summary>服务开始监听后把端口号写到这个文件。</summary>
        public string portFile;
    }

    [Serializable]
    sealed class AirHRAssemblyConfig
    {
        public string name;
        public string outputPath;
        public string[] sourceFiles = Array.Empty<string>();
        public string[] defines = Array.Empty<string>();
        public string[] references = Array.Empty<string>();
        public string langVersion;
        public bool allowUnsafe;
    }

    [Serializable]
    sealed class AirHRMessage
    {
        public string type;
        public int id;
        public string assembly;
        public string dll;
        public string pdb;
        public string source;
        public string message;
        public long ms;
        public int methods;
        public int newTypes;

        /// <summary>本轮触发的文件里声明的类型（反射全名，嵌套用 +）。</summary>
        public string[] types = Array.Empty<string>();

        public string[] files = Array.Empty<string>();
        public AirHRNotice[] notices = Array.Empty<AirHRNotice>();
        public string[] errors = Array.Empty<string>();
    }

    [Serializable]
    sealed class AirHRCommand
    {
        public string cmd;
        public string token;

        /// <summary>hello 带上 AirHRProtocol.Version。</summary>
        public int protocol;

        /// <summary>sync 的配置文件路径。</summary>
        public string config;

        /// <summary>begin 的序号，原样放进 begun 回执的 id。</summary>
        public int serial;
    }
}
