using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Air.HotReload.Editor
{
    [Serializable]
    sealed class ServerMessage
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
        public string[] files;
        public string[] warnings;
        public string[] errors;
    }

    /// <summary>外部 dotnet 服务：按需编译 Server~ 工程，启动后通过 stdin/stdout 的 JSON 行通信。</summary>
    sealed class ServerProcess : IDisposable
    {
        // 构建在后台线程执行，Unity API 只能主线程调，路径在第一次访问（主线程）时算好
        static string s_ServerProject;

        static string ServerProject
        {
            get
            {
                if (s_ServerProject == null)
                {
                    var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ServerProcess).Assembly);
                    s_ServerProject = Path.Combine(info.resolvedPath, "Server~", "AirHotReload.Server.csproj");
                }
                return s_ServerProject;
            }
        }

        static readonly string ServerOutDir = Path.Combine(HotReloadSettings.ProjectRoot, "Library", "AirHotReload", "Server");
        static string ServerDll => Path.Combine(ServerOutDir, "AirHotReload.Server.dll");

        public static void ResolvePaths() => _ = ServerProject;

        public readonly ConcurrentQueue<ServerMessage> Messages = new ConcurrentQueue<ServerMessage>();
        Process _process;

        public bool IsRunning => _process != null && !_process.HasExited;

        /// <summary>服务源码比编译产物新时需要重新编译（第一次使用、或更新了插件）。</summary>
        public static bool NeedsBuild()
        {
            if (!File.Exists(ServerDll)) return true;
            var built = File.GetLastWriteTimeUtc(ServerDll);
            var srcDir = Path.GetDirectoryName(ServerProject);
            return Directory.GetFiles(srcDir, "*.cs").Append(ServerProject).Any(f => File.GetLastWriteTimeUtc(f) > built);
        }

        /// <summary>编译服务端，阻塞到完成。约几秒，只在源码变化后发生一次。</summary>
        public static bool Build(out string log)
        {
            var psi = new ProcessStartInfo("dotnet", $"build \"{ServerProject}\" -c Release -nologo -v q -o \"{ServerOutDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    log = output;
                    return p.ExitCode == 0 && File.Exists(ServerDll);
                }
            }
            catch (Exception e)
            {
                log = "无法执行 dotnet（需要安装 .NET 8 SDK 并加入 PATH）: " + e.Message;
                return false;
            }
        }

        public void Start(string configPath)
        {
            var psi = new ProcessStartInfo("dotnet", $"\"{ServerDll}\" \"{configPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.OutputDataReceived += (_, e) => OnLine(e.Data);
            _process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data)) Messages.Enqueue(new ServerMessage { type = "stderr", message = e.Data });
            };
            _process.Exited += (_, __) => Messages.Enqueue(new ServerMessage { type = "exited" });
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        void OnLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            try
            {
                Messages.Enqueue(JsonUtility.FromJson<ServerMessage>(line));
            }
            catch (Exception)
            {
                Messages.Enqueue(new ServerMessage { type = "log", message = line });
            }
        }

        public void Send(string cmd)
        {
            if (!IsRunning) return;
            try
            {
                _process.StandardInput.WriteLine("{\"cmd\":\"" + cmd + "\"}");
                _process.StandardInput.Flush();
            }
            catch (IOException)
            {
            }
        }

        public void Dispose()
        {
            if (_process == null) return;
            try
            {
                if (!_process.HasExited)
                {
                    Send("exit");
                    if (!_process.WaitForExit(500)) _process.Kill();
                }
            }
            catch (InvalidOperationException)
            {
            }
            _process.Dispose();
            _process = null;
        }
    }
}
