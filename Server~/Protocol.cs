using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Air.HotReload.Server;

// 字段名与 Unity 侧 JsonUtility 的类一一对应，改名要两边一起改
public sealed class ServerConfig
{
    public int parentPid { get; set; }
    public string projectRoot { get; set; }
    public string outputDir { get; set; }
    public string runtimeDll { get; set; }
    public string sessionId { get; set; }
    public bool verbose { get; set; }
    public AssemblyConfig[] assemblies { get; set; } = Array.Empty<AssemblyConfig>();
    public string[] rewriterPlugins { get; set; } = Array.Empty<string>();
}

public sealed class AssemblyConfig
{
    public string name { get; set; }
    public string outputPath { get; set; }
    public string[] sourceFiles { get; set; } = Array.Empty<string>();
    public string[] defines { get; set; } = Array.Empty<string>();
    public string[] references { get; set; } = Array.Empty<string>();
    public string langVersion { get; set; }
    public bool allowUnsafe { get; set; }
}

public sealed class ServerMessage
{
    public string type { get; set; }
    public int id { get; set; }
    public string assembly { get; set; }
    public string dll { get; set; }
    public string pdb { get; set; }
    public string source { get; set; }
    public string message { get; set; }
    public long ms { get; set; }
    public int methods { get; set; }
    public string[] files { get; set; } = Array.Empty<string>();
    public string[] warnings { get; set; } = Array.Empty<string>();
    public string[] errors { get; set; } = Array.Empty<string>();
}

public sealed class ClientCommand
{
    public string cmd { get; set; }
}

public static class Wire
{
    static readonly object s_Lock = new();

    static readonly JsonSerializerOptions s_Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static void Send(ServerMessage msg)
    {
        var line = JsonSerializer.Serialize(msg, s_Options);
        lock (s_Lock)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
    }

    public static void Log(string message) => Send(new ServerMessage { type = "log", message = message });

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, s_Options);
}
