using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Air.HotReload.Editor
{
    /// <summary>服务端的编译与进程启动：按需编译 Server~ 工程到 Library/AirHotReload/Server，进程跨域重载存活。</summary>
    static class ServerBuild
    {
        // 解析 / 骨架的小对象分配多，默认 gen0 预算下 GC 过于频繁。128 MB 让首次建缓存约 8 s → 5 s，
        // Play 预热峰值多约 45 MB。这项只认环境变量，runtimeconfig 里配不了
        const string k_Gen0SizeVariable = "DOTNET_GCgen0size";
        const string k_Gen0Size = "0x8000000";

        // 构建在后台线程执行，Unity API 只能主线程调，路径在第一次访问（主线程）时算好
        static string s_ServerProject;
        static string s_Protocol;

        static string ServerProject
        {
            get
            {
                if (s_ServerProject == null)
                {
                    var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(ServerBuild).Assembly);
                    s_ServerProject = Path.Combine(info.resolvedPath, "Server~", "AirHotReload.Server.csproj");
                    s_Protocol = Path.Combine(info.resolvedPath, "Editor", "AirHRProtocol.cs");
                }
                return s_ServerProject;
            }
        }

        static readonly string ServerOutDir = Path.Combine(HotReloadSettings.ProjectRoot, "Library", "AirHotReload", "Server");
        static string ServerDll => Path.Combine(ServerOutDir, "AirHotReload.Server.dll");

        public static void ResolvePaths() => _ = ServerProject;

        /// <summary>服务端编译产物的版本，换了版本的旧进程不再复用。</summary>
        public static string BuildStamp => File.Exists(ServerDll) ? File.GetLastWriteTimeUtc(ServerDll).Ticks.ToString() : "";

        /// <summary>服务源码（含共用的协议文件）比编译产物新时需要重新编译（第一次使用、或更新了插件）。</summary>
        public static bool NeedsBuild()
        {
            if (!File.Exists(ServerDll)) return true;
            var built = File.GetLastWriteTimeUtc(ServerDll);
            var srcDir = Path.GetDirectoryName(ServerProject);
            return Directory.GetFiles(srcDir, "*.cs").Append(ServerProject).Append(s_Protocol).Any(f => File.GetLastWriteTimeUtc(f) > built);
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

        /// <summary>
        /// 启动服务进程，返回 pid。走 ShellExecute（隐藏窗口）：不继承 Unity 的句柄，也不接管它的标准输入输出，
        /// Unity 这边的进程对象随域重载释放后服务照常运行。
        /// </summary>
        public static int StartProcess(string configPath)
        {
            var psi = new ProcessStartInfo("dotnet", $"\"{ServerDll}\" \"{configPath}\"")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            // ShellExecute 不能单独给子进程传环境变量：临时设到本进程，启动后立刻还原，免得 Unity 之后起的 dotnet 进程也继承
            var previous = Environment.GetEnvironmentVariable(k_Gen0SizeVariable);
            Environment.SetEnvironmentVariable(k_Gen0SizeVariable, k_Gen0Size);
            try
            {
                using (var p = Process.Start(psi))
                {
                    return p?.Id ?? 0;
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(k_Gen0SizeVariable, previous);
            }
        }

        public static bool IsAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    return !p.HasExited;
                }
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException)
            {
                return false;
            }
        }
    }
}
