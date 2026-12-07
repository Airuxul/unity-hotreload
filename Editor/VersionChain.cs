using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 补丁之间的版本链。每个补丁都会重新生成一份新增方法和新增类型，旧补丁里的版本仍可能被调用：
    /// 旧补丁创建的委托（AddListener(新方法)）、旧补丁 new 出来的新增类型实例。
    /// 同名同签名的方法按出现顺序成链，每来一个新版本，之前所有版本都跳到它，旧引用也跑新代码。
    ///
    /// 参与成链：新增类型的全部方法与实例构造函数；补丁类上的静态方法里不带 [AirHRPatchMethod] 的
    /// （新增方法、新增属性的 get / set、初始值函数）。补丁类上的替换体已按 token 指向原方法，不参与。
    /// 新增类型的实例方法要求两版字段布局一致，否则旧实例按新代码读字段会越界，这时旧实例保持旧代码。
    /// </summary>
    static class VersionChain
    {
        const BindingFlags k_All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static readonly Dictionary<string, List<MethodBase>> s_Versions = new Dictionary<string, List<MethodBase>>();
        static readonly HashSet<string> s_LayoutWarned = new HashSet<string>();

        /// <param name="newTypes">收集补丁里的新增类型</param>
        public static void Link(Type[] types, List<Type> newTypes, List<string> warnings, List<string> errors)
        {
            foreach (var t in types)
            {
                // 编译器生成的闭包 / 状态机类型随宿主方法走，委托类型没有可替换的代码；支持类每个补丁各用各的
                if (t.IsGenericTypeDefinition || t.Name.Contains("<") || typeof(Delegate).IsAssignableFrom(t)) continue;
                if (t.GetCustomAttribute<AirHRPatchSupportAttribute>() != null) continue;
                var patchClass = t.GetCustomAttribute<AirHRPatchOfAttribute>() != null;
                if (!patchClass) newTypes.Add(t);

                foreach (var m in Members(t, patchClass))
                {
                    var key = VersionKey(m);
                    if (!s_Versions.TryGetValue(key, out var previous)) s_Versions[key] = previous = new List<MethodBase>();
                    foreach (var old in previous)
                    {
                        if (!m.IsStatic && !SameLayout(old.DeclaringType, t))
                        {
                            if (s_LayoutWarned.Add(t.FullName)) warnings.Add($"新增类型 {t.FullName} 的字段变了，之前创建的实例继续跑旧代码");
                            continue;
                        }
                        try
                        {
                            MethodHooks.SetImplementation(old, m);
                        }
                        catch (Exception e)
                        {
                            errors.Add($"{t.FullName}.{m.Name}: 旧版本转到新版本失败 {e.Message}");
                        }
                    }
                    previous.Add(m);
                }
            }
        }

        public static void Clear()
        {
            s_Versions.Clear();
            s_LayoutWarned.Clear();
        }

        static IEnumerable<MethodBase> Members(Type t, bool patchClass)
        {
            IEnumerable<MethodBase> methods = t.GetMethods(k_All);
            methods = patchClass
                ? methods.Where(m => m.IsStatic && m.GetCustomAttribute<AirHRPatchMethodAttribute>() == null)
                : methods.Concat(t.GetConstructors(k_All).Where(c => !c.IsStatic));
            return methods.Where(m => !m.IsAbstract && !m.IsGenericMethodDefinition && !m.Name.Contains("<"));
        }

        static string VersionKey(MethodBase m)
        {
            var parameters = string.Join(",", m.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name));
            var ret = m is MethodInfo mi ? mi.ReturnType.FullName ?? mi.ReturnType.Name : "ctor";
            return $"{m.DeclaringType.FullName}::{m.Name}({parameters}){ret}";
        }

        // 按名字比：两版新增类型是不同的 Type，但字段名、类型名、顺序都一样时内存布局相同
        static bool SameLayout(Type a, Type b)
        {
            if (a == b) return true;
            if (a == null || b == null || a.FullName != b.FullName || a.IsValueType != b.IsValueType) return false;
            var fa = a.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            var fb = b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (fa.Length != fb.Length) return false;
            for (var i = 0; i < fa.Length; i++)
            {
                if (fa[i].Name != fb[i].Name || fa[i].FieldType.FullName != fb[i].FieldType.FullName) return false;
                var ta = fa[i].FieldType;
                if (ta.IsValueType && !ta.IsPrimitive && !ta.IsEnum && !SameLayout(ta, fb[i].FieldType)) return false;
            }
            return a.IsValueType || SameLayout(a.BaseType, b.BaseType);
        }
    }
}
