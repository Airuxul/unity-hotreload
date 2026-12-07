using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 原方法入口的跳转表。每个入口分两层：
    /// 实现层：原代码，或补丁里的替换体（源码改了方法体 / 版本链指向新版本）；
    /// 分发层：可选的分发函数（新增 override 覆盖了它、或它本身被删掉），分发不到时回到实现层。
    /// 按机器码地址记：泛型类的引用类型实例共用一份代码，不同 MethodBase 可能是同一个入口。
    /// </summary>
    static class MethodHooks
    {
        sealed class Hook
        {
            public IntPtr Address;
            public byte[] OriginalBytes;
            public IntPtr Trampoline;
            public MethodBase Implementation;
            public MethodBase Dispatcher;
        }

        static readonly Dictionary<IntPtr, Hook> s_Hooks = new Dictionary<IntPtr, Hook>();

        /// <summary>实现层换成 replacement；null 恢复原代码。</summary>
        public static void SetImplementation(MethodBase original, MethodBase replacement)
        {
            Update(original, h => h.Implementation = replacement);
        }

        /// <summary>分发层装上分发函数；null 撤掉。</summary>
        public static void SetDispatcher(MethodBase original, MethodBase dispatcher)
        {
            Update(original, h => h.Dispatcher = dispatcher);
        }

        /// <summary>实现层的入口：替换体，或原代码（入口被分发函数占着时走 trampoline）。</summary>
        public static IntPtr ImplementationEntry(MethodBase original)
        {
            var address = NativeDetour.Prepare(original);
            if (!s_Hooks.TryGetValue(address, out var hook)) return address;
            if (hook.Implementation != null) return NativeDetour.Prepare(hook.Implementation);
            return hook.Trampoline != IntPtr.Zero ? hook.Trampoline : address;
        }

        public static void RestoreAll()
        {
            foreach (var hook in s_Hooks.Values) NativeDetour.Restore(hook.Address, hook.OriginalBytes);
            s_Hooks.Clear();
            NativeDetour.FreeTrampolines();
        }

        static void Update(MethodBase original, Action<Hook> change)
        {
            var address = NativeDetour.Prepare(original);
            if (!s_Hooks.TryGetValue(address, out var hook))
            {
                hook = new Hook { Address = address, OriginalBytes = NativeDetour.Read(address) };
                s_Hooks.Add(address, hook);
            }
            change(hook);

            // 先备好 trampoline 再改入口：分发函数装上后随时可能要执行原代码
            if (hook.Dispatcher != null && hook.Trampoline == IntPtr.Zero)
            {
                hook.Trampoline = NativeDetour.Trampoline(address, hook.OriginalBytes);
            }

            var target = hook.Dispatcher ?? hook.Implementation;
            if (target != null)
            {
                NativeDetour.WriteJump(address, NativeDetour.Prepare(target));
            }
            else
            {
                NativeDetour.Restore(address, hook.OriginalBytes);
                // 有 trampoline 的留着：别处可能还拿着它的地址，退出 Play 时统一释放
                if (hook.Trampoline == IntPtr.Zero) s_Hooks.Remove(address);
            }
        }
    }
}
