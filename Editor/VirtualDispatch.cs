using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 新增 / 删除 override 后的虚调用。CLR 不能改已加载类型的虚表，于是在虚表实际指向的原方法入口上装分发函数
    /// （服务端生成，[AirHRPatchDispatch]），分发函数调 AirHRRuntime.Virtual，这里按对象实际类型找实现：
    /// 从实际类型往上到入口方法所在类型，第一个新增 override 胜出；都没有就执行入口方法当前的实现（替换体或原代码）；
    /// 入口方法本身被删掉时继续往上找基类的实现。base.M() 走同一套查找，起点是调用所在类型的基类。
    /// 只看新增 override：虚表能进到这个入口，说明实际类型到入口之间没有别的原有 override（删掉的除外，它们有自己的分发函数）。
    /// </summary>
    sealed class VirtualDispatch : IAirHRVirtualResolver
    {
        const BindingFlags k_Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        const BindingFlags k_PatchStatics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>虚方法按基定义（module + token，泛型各实例相同）区分；Unity 消息方法不是虚方法，按名字和参数区分。</summary>
        readonly struct Slot : IEquatable<Slot>
        {
            readonly Module m_Module;
            readonly int m_Token;
            readonly string m_Message;

            Slot(Module module, int token, string message)
            {
                m_Module = module;
                m_Token = token;
                m_Message = message;
            }

            public bool IsMessage => m_Message != null;

            public static Slot Of(MethodBase m)
            {
                if (m is MethodInfo { IsVirtual: true } mi)
                {
                    var root = mi.GetBaseDefinition();
                    return new Slot(root.Module, root.MetadataToken, null);
                }
                return new Slot(null, 0, m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.FullName)) + ")");
            }

            public bool Equals(Slot other) => m_Module == other.m_Module && m_Token == other.m_Token && m_Message == other.m_Message;
            public override bool Equals(object obj) => obj is Slot s && Equals(s);
            public override int GetHashCode() => m_Message?.GetHashCode() ?? m_Token ^ m_Module.GetHashCode();
        }

        sealed class Patch
        {
            public readonly List<(Type owner, MethodBase overridden, MethodInfo implementation)> Overrides = new List<(Type, MethodBase, MethodInfo)>();
            public readonly List<(MethodBase target, MethodInfo dispatcher, bool removed)> Dispatchers = new List<(MethodBase, MethodInfo, bool)>();
        }

        /// <summary>所有程序集当前补丁合并后的查找表，补丁应用时整体替换。</summary>
        sealed class Table
        {
            public readonly Dictionary<(Type, Slot), MethodInfo> Overrides = new Dictionary<(Type, Slot), MethodInfo>();
            public readonly HashSet<(Type, Slot)> Removed = new HashSet<(Type, Slot)>();
        }

        static readonly VirtualDispatch s_Resolver = new VirtualDispatch();
        static readonly Dictionary<string, Patch> s_ByAssembly = new Dictionary<string, Patch>();
        static readonly Dictionary<MethodBase, MethodInfo> s_Installed = new Dictionary<MethodBase, MethodInfo>();
        static readonly ConcurrentDictionary<(Type, MethodBase), IntPtr> s_VirtualCache = new ConcurrentDictionary<(Type, MethodBase), IntPtr>();
        static readonly ConcurrentDictionary<(Type, Slot), MethodBase> s_DeclaredCache = new ConcurrentDictionary<(Type, Slot), MethodBase>();
        static volatile Table s_Table = new Table();

        /// <summary>读出补丁里的新增 override 与分发函数，替换该程序集上一版的登记，再按合并结果装卸分发函数。</summary>
        public static void Apply(string assembly, Type[] types, List<string> errors)
        {
            AirHRRuntime.Resolver = s_Resolver;
            var patch = new Patch();
            var support = types.FirstOrDefault(t => t.GetCustomAttribute<AirHRPatchSupportAttribute>() != null);
            MethodBase Field(string name) => (MethodBase)support.GetField(name, k_PatchStatics).GetValue(null);

            try
            {
                foreach (var t in types)
                {
                    var patchOf = t.GetCustomAttribute<AirHRPatchOfAttribute>();
                    if (patchOf == null) continue;
                    foreach (var m in t.GetMethods(k_PatchStatics))
                    {
                        if (m.GetCustomAttribute<AirHRPatchOverrideAttribute>() is { } o) patch.Overrides.Add((patchOf.Original, Field(o.Overridden), m));
                    }
                }
                foreach (var m in support?.GetMethods(k_PatchStatics) ?? Array.Empty<MethodInfo>())
                {
                    if (m.GetCustomAttribute<AirHRPatchDispatchAttribute>() is { } d) patch.Dispatchers.Add((Field(d.Target), m, d.Removed));
                }
            }
            catch (Exception e)
            {
                // 支持类的静态构造函数按名字找原方法，找不到时整个补丁的 override 都不生效
                errors.Add("读取新增 override 失败：" + (e.InnerException ?? e).Message);
                return;
            }

            s_ByAssembly[assembly] = patch;
            Rebuild(errors);
        }

        public static void Clear(string assembly)
        {
            if (s_ByAssembly.Remove(assembly)) Rebuild(new List<string>());
        }

        /// <summary>退出 Play：入口由 MethodHooks.RestoreAll 统一还原，这里只清状态。</summary>
        public static void Reset()
        {
            s_ByAssembly.Clear();
            s_Installed.Clear();
            s_Table = new Table();
            s_VirtualCache.Clear();
            AirHRRuntime.Resolver = null;
        }

        static void Rebuild(List<string> errors)
        {
            var table = new Table();
            var wanted = new Dictionary<MethodBase, MethodInfo>();
            foreach (var patch in s_ByAssembly.Values)
            {
                foreach (var (owner, overridden, implementation) in patch.Overrides) table.Overrides[(Definition(owner), Slot.Of(overridden))] = implementation;
                foreach (var (target, dispatcher, removed) in patch.Dispatchers)
                {
                    if (removed) table.Removed.Add((Definition(target.DeclaringType), Slot.Of(target)));
                    if (!wanted.ContainsKey(target)) wanted.Add(target, dispatcher);
                }
            }

            // 先换表再装分发函数：分发函数一装上就可能被调用
            s_Table = table;
            s_VirtualCache.Clear();

            foreach (var target in s_Installed.Keys.Where(t => !wanted.ContainsKey(t)).ToList())
            {
                MethodHooks.SetDispatcher(target, null);
                s_Installed.Remove(target);
            }
            foreach (var pair in wanted)
            {
                if (s_Installed.TryGetValue(pair.Key, out var current) && current == pair.Value) continue;
                try
                {
                    MethodHooks.SetDispatcher(pair.Key, pair.Value);
                    s_Installed[pair.Key] = pair.Value;
                }
                catch (Exception e)
                {
                    errors.Add($"{pair.Key.DeclaringType?.FullName}.{pair.Key.Name}: 装分发函数失败，新增 / 删除的 override 不生效（{e.Message}）");
                }
            }
        }

        // ───────────── 查找 ─────────────

        public IntPtr Virtual(Type runtimeType, MethodBase entered)
        {
            return s_VirtualCache.GetOrAdd((runtimeType, entered), key => ResolveVirtual(key.Item1, key.Item2));
        }

        public IntPtr Base(Type from, MethodBase method)
        {
            return ResolveFrom(from.BaseType, Slot.Of(method));
        }

        static IntPtr ResolveVirtual(Type runtimeType, MethodBase entered)
        {
            var table = s_Table;
            var slot = Slot.Of(entered);
            var stop = Definition(entered.DeclaringType);
            var t = runtimeType;
            for (; t != null && Definition(t) != stop; t = t.BaseType)
            {
                if (table.Overrides.TryGetValue((Definition(t), slot), out var implementation)) return NativeDetour.Prepare(implementation);
            }
            if (t == null) throw new InvalidOperationException($"{runtimeType} 不是 {entered.DeclaringType} 的子类，分发函数被错误调用");
            return table.Removed.Contains((stop, slot)) ? ResolveFrom(t.BaseType, slot) : MethodHooks.ImplementationEntry(On(t, entered));
        }

        static IntPtr ResolveFrom(Type start, Slot slot)
        {
            var table = s_Table;
            for (var t = start; t != null; t = t.BaseType)
            {
                var key = (Definition(t), slot);
                if (table.Overrides.TryGetValue(key, out var implementation)) return NativeDetour.Prepare(implementation);
                if (Declared(t, slot) is { } declared && !table.Removed.Contains(key)) return MethodHooks.ImplementationEntry(declared);
            }
            if (slot.IsMessage) return NativeDetour.Prepare(typeof(AirHRRuntime).GetMethod(nameof(AirHRRuntime.Nothing)));
            throw new MissingMethodException($"{start} 之上找不到 base 调用的实现");
        }

        /// <summary>t 自己声明的、属于 slot 的非抽象方法。</summary>
        static MethodBase Declared(Type t, Slot slot)
        {
            return s_DeclaredCache.GetOrAdd((t, slot), key => key.Item1.GetMethods(k_Declared).FirstOrDefault(m => !m.IsAbstract && Slot.Of(m).Equals(key.Item2)));
        }

        static Type Definition(Type t) => t.IsGenericType && !t.IsGenericTypeDefinition ? t.GetGenericTypeDefinition() : t;

        // 泛型类的不同实例：取 t 这个实例上的同一个方法
        static MethodBase On(Type t, MethodBase m) => t == m.DeclaringType || !t.IsGenericType ? m : MethodBase.GetMethodFromHandle(m.MethodHandle, t.TypeHandle);
    }
}
