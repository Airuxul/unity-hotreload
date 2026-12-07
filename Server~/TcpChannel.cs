using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Air.HotReload.Server;

/// <summary>JSON 行的读写。协议类型在 Editor/AirHRProtocol.cs，只有 public 字段。</summary>
static class AirHRJson
{
    static readonly JsonSerializerOptions s_Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        IncludeFields = true,
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, s_Options);

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, s_Options);
}

/// <summary>服务端发给 Unity 的消息出口。</summary>
interface IMessageSink
{
    void Send(AirHRMessage msg);
}

static class MessageSinkExtensions
{
    public static void Log(this IMessageSink sink, string message) => sink.Send(new AirHRMessage { type = AirHRMessages.Log, message = message });
}

/// <summary>调试模式（--once / --bench）：消息写 stdout。</summary>
sealed class ConsoleSink : IMessageSink
{
    public void Send(AirHRMessage msg)
    {
        Console.Out.WriteLine(AirHRJson.Write(msg));
        Console.Out.Flush();
    }
}

/// <summary>
/// 常驻模式：经本机 TCP 发给 Unity。Unity 域重载时连接会断，服务不退出，断开期间的消息攒着，重连后补发。
/// 日志另写一份到文件：Unity 没连上时（启动中、域重载中）出的错也能查。
/// </summary>
sealed class TcpChannel : IMessageSink
{
    const int k_Backlog = 200;

    readonly object _lock = new();
    readonly Queue<string> _backlog = new();
    readonly string _token;
    readonly StreamWriter _logFile;
    TcpClient _client;
    StreamWriter _writer;

    public TcpChannel(string token, string logFile)
    {
        _token = token;
        _logFile = new StreamWriter(new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Send(AirHRMessage msg)
    {
        var line = AirHRJson.Write(msg);
        lock (_lock)
        {
            if (msg.type is AirHRMessages.Log or AirHRMessages.Error or AirHRMessages.Fatal) WriteLogFile(msg.type + " " + (msg.message ?? string.Join(" | ", msg.errors)));
            if (_writer != null && TryWrite(_writer, line)) return;
            _backlog.Enqueue(line);
            while (_backlog.Count > k_Backlog) _backlog.Dequeue();
        }
    }

    void WriteLogFile(string text)
    {
        try { _logFile.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {text}"); }
        catch (IOException) { }
    }

    /// <summary>只监听 127.0.0.1，端口由系统分配后写入 portFile。每次只服务一个连接，新连接顶掉旧的。</summary>
    public void Listen(string portFile, Action<AirHRCommand> onCommand)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var tmp = portFile + ".tmp";
        File.WriteAllText(tmp, port.ToString());
        File.Move(tmp, portFile, true);

        new Thread(() =>
        {
            while (true)
            {
                var client = listener.AcceptTcpClient();
                new Thread(() => Serve(client, onCommand)) { IsBackground = true, Name = "client" }.Start();
            }
        }) { IsBackground = true, Name = "accept" }.Start();
    }

    void Serve(TcpClient client, Action<AirHRCommand> onCommand)
    {
        StreamWriter writer = null;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var reader = new StreamReader(stream, new UTF8Encoding(false));
            writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            client.ReceiveTimeout = 5000;
            var hello = AirHRJson.Read<AirHRCommand>(reader.ReadLine() ?? "{}");
            if (hello?.cmd != AirHRCommands.Hello || !SameToken(hello.token, _token)) return;
            if (hello.protocol != AirHRProtocol.Version)
            {
                TryWrite(writer, AirHRJson.Write(new AirHRMessage { type = AirHRMessages.Fatal, message = $"协议版本不一致（Unity {hello.protocol}，服务 {AirHRProtocol.Version}），需要重启服务" }));
                return;
            }
            client.ReceiveTimeout = 0;

            lock (_lock)
            {
                _client?.Close();
                _client = client;
                _writer = writer;
                while (_backlog.Count > 0 && TryWrite(writer, _backlog.Peek())) _backlog.Dequeue();
            }

            string line;
            while ((line = reader.ReadLine()) != null)
            {
                AirHRCommand cmd;
                try { cmd = AirHRJson.Read<AirHRCommand>(line); }
                catch (JsonException) { continue; }
                if (cmd != null) onCommand(cmd);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or JsonException)
        {
        }
        finally
        {
            lock (_lock)
            {
                if (_writer == writer)
                {
                    _client = null;
                    _writer = null;
                }
            }
            client.Close();
        }
    }

    static bool TryWrite(StreamWriter writer, string line)
    {
        try
        {
            writer.WriteLine(line);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            return false;
        }
    }

    static bool SameToken(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }
}
