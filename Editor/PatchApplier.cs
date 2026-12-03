using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Air.HotReload.Editor
{
    /// <summary>加载补丁程序集，把原方法跳转到补丁方法；源码改回 baseline 的方法恢复原实现。</summary>
    static class PatchApplier
    {
        sealed class Hook
        {
            public IntPtr Address;
            public byte[] OriginalBytes;
        }

        const BindingFlags k_All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static readonly Dictionary<MethodBase, Hook> s_Hooks = new Dictionary<MethodBase, Hook>();
        static readonly Dictionary<string, HashSet<MethodBase>> s_ByAssembly = new Dictionary<string, HashSet<MethodBase>>();

        public static void Apply(PatchInfo info, string dllPath, string pdbPath, List<string> errors)
        {
            var sw = Stopwatch.StartNew();
            var raw = File.ReadAllBytes(dllPath);
            var pdb = pdbPath != null && File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;
            var patchAsm = pdb != null ? Assembly.Load(raw, pdb) : Assembly.Load(raw);

            Type[] types;
            try
            {
                types = patchAsm.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                foreach (var le in e.LoaderExceptions.Where(x => x != null).Take(5)) errors.Add("补丁类型加载失败: " + le.Message);
                return;
            }

            foreach (var t in types)
            {
                foreach (var m in t.GetMethods(k_All)) NativeDetour.SkipVisibility(m);
                foreach (var c in t.GetConstructors(k_All)) NativeDetour.SkipVisibility(c);
            }

            var applied = new HashSet<MethodBase>();
            foreach (var t in types)
            {
                var patchOf = t.GetCustomAttribute<PatchOfAttribute>();
                if (patchOf == null) continue;
                var module = patchOf.Original.Module;
                foreach (var m in t.GetMethods(k_All))
                {
                    var attr = m.GetCustomAttribute<PatchMethodAttribute>();
                    if (attr == null) continue;

                    MethodBase original;
                    try
                    {
                        original = module.ResolveMethod(attr.OriginalToken);
                    }
                    catch (Exception e)
                    {
                        errors.Add($"{patchOf.Original.FullName}.{m.Name}: 找不到原方法 0x{attr.OriginalToken:X8}（{e.Message}）");
                        continue;
                    }
                    if (original.IsStatic != m.IsStatic || original.GetParameters().Length != m.GetParameters().Length || original.Name != m.Name)
                    {
                        errors.Add($"{patchOf.Original.FullName}.{original.Name}: 签名与补丁方法 {m.Name} 不一致，跳过");
                        continue;
                    }

                    try
                    {
                        Detour(original, m);
                        applied.Add(original);
                    }
                    catch (Exception e)
                    {
                        errors.Add($"{patchOf.Original.FullName}.{original.Name}: 替换失败 {e.Message}");
                    }
                }
            }

            // 同程序集的补丁是累计生成的：上一版替换过、这一版没有的方法，说明源码已改回 baseline
            if (s_ByAssembly.TryGetValue(info.Assembly, out var previous))
            {
                foreach (var m in previous)
                {
                    if (applied.Contains(m)) continue;
                    Restore(m);
                    info.RestoredMethods.Add(m);
                }
            }
            s_ByAssembly[info.Assembly] = applied;
            info.PatchedMethods.AddRange(applied);
            info.ApplyMs = sw.ElapsedMilliseconds;
        }

        static void Detour(MethodBase original, MethodBase replacement)
        {
            var to = NativeDetour.Prepare(replacement);
            if (!s_Hooks.TryGetValue(original, out var hook))
            {
                var from = NativeDetour.Prepare(original);
                hook = new Hook { Address = from, OriginalBytes = NativeDetour.Read(from) };
                s_Hooks.Add(original, hook);
            }
            NativeDetour.WriteJump(hook.Address, to);
        }

        static void Restore(MethodBase original)
        {
            if (!s_Hooks.TryGetValue(original, out var hook)) return;
            NativeDetour.Write(hook.Address, hook.OriginalBytes);
            s_Hooks.Remove(original);
        }

        /// <summary>程序集的源码全部改回 baseline（服务端返回空补丁）时，恢复该程序集所有被替换的方法。</summary>
        public static List<MethodBase> RestoreAssembly(string assembly)
        {
            var restored = new List<MethodBase>();
            if (!s_ByAssembly.TryGetValue(assembly, out var methods)) return restored;
            foreach (var m in methods)
            {
                Restore(m);
                restored.Add(m);
            }
            s_ByAssembly.Remove(assembly);
            return restored;
        }

        /// <summary>退出 Play 时还原全部方法，编辑模式下继续跑原代码。</summary>
        public static void RestoreAll()
        {
            foreach (var m in s_Hooks.Keys.ToList()) Restore(m);
            s_ByAssembly.Clear();
        }
    }
}
