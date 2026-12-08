using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor.Compilation;
using UnityEngine;

namespace Air.HotReload.Editor
{
    /// <summary>按当前编译管线与设置生成服务配置。</summary>
    static class ServerConfigFactory
    {
        public static string OutputDir(string session) => Path.Combine(HotReloadSettings.ProjectRoot, "Temp", "AirHotReload", session);

        public static AirHRServerConfig Create(string session, string token)
        {
            var outputDir = OutputDir(session);
            var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.Editor)
                .Where(HotReloadSettings.Participates)
                .Select(a => new AirHRAssemblyConfig
                {
                    name = a.name,
                    outputPath = a.outputPath,
                    sourceFiles = a.sourceFiles.Select(HotReloadSettings.PhysicalPath).ToArray(),
                    defines = a.defines,
                    references = a.allReferences.Select(HotReloadSettings.PhysicalPath).ToArray(),
                    langVersion = a.compilerOptions.LanguageVersion,
                    allowUnsafe = a.compilerOptions.AllowUnsafeCode,
                })
                .ToArray();

            return new AirHRServerConfig
            {
                parentPid = System.Diagnostics.Process.GetCurrentProcess().Id,
                projectRoot = HotReloadSettings.ProjectRoot,
                outputDir = outputDir,
                cacheDir = "Library/AirHotReload/Cache",
                runtimeDll = "Library/ScriptAssemblies/com.air.UnityHotReload.Runtime.dll",
                sessionId = session,
                verbose = HotReloadSettings.Verbose,
                assemblies = assemblies,
                rewriterPlugins = HotReloadSettings.AllRewriterPlugins,
                exclude = HotReloadSettings.Exclude,
                unityMessages = HotReloadSettings.UnityMessages,
                token = token,
                portFile = Path.Combine(outputDir, "port"),
            };
        }

        /// <summary>配置内容 + 各程序集 dll 的修改时间：都没变就不必让服务端同步。</summary>
        public static string SyncStamp(AirHRServerConfig config)
        {
            var sb = new StringBuilder(JsonUtility.ToJson(config));
            foreach (var a in config.assemblies)
            {
                var dll = Path.Combine(HotReloadSettings.ProjectRoot, a.outputPath);
                sb.Append('|').Append(File.Exists(dll) ? File.GetLastWriteTimeUtc(dll).Ticks : 0);
            }
            using (var md5 = MD5.Create())
            {
                return BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
            }
        }

        /// <summary>写到 outputDir 下，返回路径。先写临时文件再换名，服务端不会读到半截。</summary>
        public static string Write(AirHRServerConfig config, string fileName)
        {
            Directory.CreateDirectory(config.outputDir);
            var path = Path.Combine(config.outputDir, fileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonUtility.ToJson(config));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            return path;
        }
    }
}
