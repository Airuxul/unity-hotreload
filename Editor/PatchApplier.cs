using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Air.HotReload.Editor
{
    /// <summary>补丁应用的一个环节。Apply 按顺序执行；整个程序集改回原样时 RestoreAssembly，退 Play 时 RestoreAll。</summary>
    interface IPatchStage
    {
        void Apply(Type[] types, AirHRPatchInfo info, List<string> errors);

        void RestoreAssembly(string assembly, AirHRPatchInfo info);

        void RestoreAll();
    }

    /// <summary>
    /// 加载补丁程序集后依次交给各环节：原方法的实现换成替换体（源码改回 baseline 的恢复原实现）、
    /// 新增方法 / 类型的版本链、新增 / 删除的 override 分发。
    /// </summary>
    static class PatchApplier
    {
        const BindingFlags k_All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static readonly IPatchStage[] s_Stages = { new MethodRedirectStage(), new VersionChainStage(), new VirtualDispatchStage() };

        public static void Apply(AirHRPatchInfo info, string dllPath, string pdbPath, List<string> errors)
        {
            var sw = Stopwatch.StartNew();
            var types = Load(dllPath, pdbPath, errors);
            if (types == null) return;
            foreach (var stage in s_Stages) stage.Apply(types, info, errors);
            info.ApplyMs = sw.ElapsedMilliseconds;
        }

        /// <summary>程序集的源码全部改回 baseline（服务端返回空补丁）时，恢复该程序集所有被替换的方法。</summary>
        public static void RestoreAssembly(string assembly, AirHRPatchInfo info)
        {
            foreach (var stage in s_Stages) stage.RestoreAssembly(assembly, info);
        }

        /// <summary>退出 Play 时还原全部方法，编辑模式下继续跑原代码。</summary>
        public static void RestoreAll()
        {
            MethodHooks.RestoreAll();
            foreach (var stage in s_Stages) stage.RestoreAll();
        }

        static Type[] Load(string dllPath, string pdbPath, List<string> errors)
        {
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
                return null;
            }

            // 补丁代码要访问原类型的 private 成员，JIT 前关掉可见性检查
            foreach (var t in types)
            {
                foreach (var m in t.GetMethods(k_All)) NativeDetour.SkipVisibility(m);
                foreach (var c in t.GetConstructors(k_All)) NativeDetour.SkipVisibility(c);
            }
            return types;
        }

        /// <summary>补丁类上带 [AirHRPatchMethod(token)] 的方法：原方法的实现换成它。补丁是累计生成的，新补丁里没有的就该恢复。</summary>
        sealed class MethodRedirectStage : IPatchStage
        {
            readonly Dictionary<string, HashSet<MethodBase>> _byAssembly = new Dictionary<string, HashSet<MethodBase>>();

            public void Apply(Type[] types, AirHRPatchInfo info, List<string> errors)
            {
                var applied = Redirect(types, errors);
                // 上一版替换过、这一版没有的方法，说明源码已改回 baseline
                if (_byAssembly.TryGetValue(info.Assembly, out var previous))
                {
                    foreach (var m in previous.Where(m => !applied.Contains(m)))
                    {
                        MethodHooks.SetImplementation(m, null);
                        info.RestoredMethods.Add(m);
                    }
                }
                _byAssembly[info.Assembly] = applied;
                info.PatchedMethods.AddRange(applied);
            }

            static HashSet<MethodBase> Redirect(Type[] types, List<string> errors)
            {
                var applied = new HashSet<MethodBase>();
                foreach (var t in types)
                {
                    var patchOf = t.GetCustomAttribute<AirHRPatchOfAttribute>();
                    if (patchOf == null) continue;
                    var module = patchOf.Original.Module;
                    foreach (var m in t.GetMethods(k_All))
                    {
                        var attr = m.GetCustomAttribute<AirHRPatchMethodAttribute>();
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
                        // 替换体是静态方法，原实例方法的对象是第一个参数
                        var expected = original.GetParameters().Length + (original.IsStatic ? 0 : 1);
                        if (!m.IsStatic || m.GetParameters().Length != expected)
                        {
                            errors.Add($"{patchOf.Original.FullName}.{original.Name}: 签名与补丁方法 {m.Name} 不一致，跳过");
                            continue;
                        }

                        try
                        {
                            MethodHooks.SetImplementation(original, m);
                            applied.Add(original);
                        }
                        catch (Exception e)
                        {
                            errors.Add($"{patchOf.Original.FullName}.{original.Name}: 替换失败 {e.Message}");
                        }
                    }
                }
                return applied;
            }

            public void RestoreAssembly(string assembly, AirHRPatchInfo info)
            {
                if (!_byAssembly.TryGetValue(assembly, out var methods)) return;
                foreach (var m in methods) MethodHooks.SetImplementation(m, null);
                _byAssembly.Remove(assembly);
                info.RestoredMethods.AddRange(methods);
            }

            public void RestoreAll() => _byAssembly.Clear();
        }

        sealed class VersionChainStage : IPatchStage
        {
            public void Apply(Type[] types, AirHRPatchInfo info, List<string> errors)
            {
                var warnings = new List<string>();
                VersionChain.Link(types, info.NewTypes, warnings, errors);
                if (warnings.Count == 0) return;
                info.Notices = info.Notices.Concat(warnings.Select(w => new AirHRNotice { kind = AirHRNoticeKinds.NeedsRecompile, message = w })).ToArray();
            }

            // 版本链跨补丁累计，程序集改回原样时旧版本仍可能被旧委托调用，留着
            public void RestoreAssembly(string assembly, AirHRPatchInfo info)
            {
            }

            public void RestoreAll() => VersionChain.Clear();
        }

        sealed class VirtualDispatchStage : IPatchStage
        {
            public void Apply(Type[] types, AirHRPatchInfo info, List<string> errors) => VirtualDispatch.Apply(info.Assembly, types, errors);

            public void RestoreAssembly(string assembly, AirHRPatchInfo info) => VirtualDispatch.Clear(assembly);

            public void RestoreAll() => VirtualDispatch.Reset();
        }
    }
}
