using System;
using System.Collections.Generic;
using System.Reflection;

namespace Air.HotReload
{
    /// <summary>新增 / 删除 override 后的虚调用解析，由编辑器侧实现（只有它知道哪些方法被替换、装了分发）。</summary>
    public interface IAirHRVirtualResolver
    {
        /// <summary>分发函数里：对象实际类型是 runtimeType，从原方法 entered 的入口进来。返回这次调用的实现入口。</summary>
        IntPtr Virtual(Type runtimeType, MethodBase entered);

        /// <summary>from 里的 base.M()：from 之上最近的实现入口（新增 override 优先），不经过分发函数。</summary>
        IntPtr Base(Type from, MethodBase method);
    }

    /// <summary>
    /// 补丁代码调用的辅助函数，由服务端生成调用，不给业务代码直接用。
    /// 补丁里引用的原方法是补丁类上的 MethodBase 静态字段（Method 求值一次）；
    /// 非虚调用由生成的调用桩经函数指针执行，入口由 Virtual / Base / Entry 给出。
    /// </summary>
    public static unsafe class AirHRRuntime
    {
        const BindingFlags k_Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        static readonly Dictionary<(Type, string), FieldInfo> s_Fields = new Dictionary<(Type, string), FieldInfo>();

        public static IAirHRVirtualResolver Resolver;

        /// <summary>
        /// 按名字和参数类型取 declaringType 上声明的方法（构造函数名 .ctor）。编译引用的可能是 reference assembly，
        /// metadata token 和运行时对不上，所以不用 token。
        /// </summary>
        public static MethodBase Method(Type declaringType, string name, params Type[] parameters)
        {
            MethodBase method = name == ".ctor"
                ? declaringType.GetConstructor(k_Declared, null, parameters, null)
                : declaringType.GetMethod(name, k_Declared, null, parameters, null);
            return method ?? throw new MissingMethodException(declaringType.FullName, name);
        }

        /// <summary>分发函数：按对象实际类型找实现。</summary>
        public static IntPtr Virtual(object self, MethodBase entered)
        {
            if (self == null) throw new NullReferenceException();
            return Resolver.Virtual(self.GetType(), entered);
        }

        /// <summary>from 里的 base.M()。</summary>
        public static IntPtr Base(Type from, MethodBase method) => Resolver.Base(from, method);

        /// <summary>构造函数链 this(...) / base(...)：直接调方法入口，被热更过的入口已跳到最新实现。</summary>
        public static IntPtr Entry(MethodBase method) => method.MethodHandle.GetFunctionPointer();

        /// <summary>readonly 字段的可写引用：构造函数的替换体是普通方法，C# 不允许在里面给 readonly 字段赋值。</summary>
        public static ref T Writable<T>(in T value)
        {
            return ref ((delegate*<in T, ref T>)(delegate*<ref byte, ref byte>)&RefIdentity)(in value);
        }

        static ref byte RefIdentity(ref byte b) => ref b;

        /// <summary>删掉的 Unity 消息方法、基类也没有同名方法时的实现。多传的参数由调用方清理，x64 下无害。</summary>
        public static object Nothing(object self) => null;

        // field-like event 在声明类外部只能 += / -=，补丁类在外部，读委托只能走反射取后备字段
        public static T EventField<T>(object owner, Type declaringType, string name) where T : class
        {
            var field = Field(declaringType, name);
            return (T)field.GetValue(field.IsStatic ? null : owner);
        }

        /// <summary>给 { get; } 自动属性、字段式事件的后备字段赋值：C# 在类外写不了，构造函数的替换体走反射。</summary>
        public static void SetField(object owner, Type declaringType, string name, object value)
        {
            Field(declaringType, name).SetValue(owner, value);
        }

        static FieldInfo Field(Type declaringType, string name)
        {
            FieldInfo field;
            lock (s_Fields)
            {
                if (!s_Fields.TryGetValue((declaringType, name), out field))
                {
                    field = declaringType.GetField(name, k_Declared);
                    s_Fields.Add((declaringType, name), field);
                }
            }
            if (field == null) throw new MissingFieldException(declaringType.FullName, name);
            return field;
        }
    }
}
