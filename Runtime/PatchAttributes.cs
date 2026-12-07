using System;

namespace Air.HotReload
{
    // 补丁方法都是静态方法，原来的实例方法第一个参数是对象（class 传引用，struct 传 ref）。
    // Mono x64 下第一个参数是引用的静态方法与实例方法调用约定相同（大 struct 返回值的隐藏指针也排在它后面），
    // 所以替换体、分发函数都能直接装到原方法入口上。

    /// <summary>补丁类型对应的原类型，由服务端生成，Unity 侧据此定位原方法。</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class AirHRPatchOfAttribute : Attribute
    {
        public readonly Type Original;

        public AirHRPatchOfAttribute(Type original)
        {
            Original = original;
        }
    }

    /// <summary>替换原方法（AirHRPatchOf 类型里的 metadata token）的实现。</summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class AirHRPatchMethodAttribute : Attribute
    {
        public readonly int OriginalToken;

        public AirHRPatchMethodAttribute(int originalToken)
        {
            OriginalToken = originalToken;
        }
    }

    /// <summary>
    /// 新增 override 的实现。Overridden 是 [AirHRPatchSupport] 类上 MethodBase 静态字段的名字，
    /// 字段值是虚表里被它覆盖的原方法（AirHRPatchOf 类型之上最近的实现）。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class AirHRPatchOverrideAttribute : Attribute
    {
        public readonly string Overridden;

        public AirHRPatchOverrideAttribute(string overridden)
        {
            Overridden = overridden;
        }
    }

    /// <summary>
    /// 分发函数，装在 Target（含义同 AirHRPatchOverride.Overridden）的入口上，经 AirHRRuntime.Virtual 转到这次调用的实现。
    /// Removed：Target 已从源码里删掉（删掉的 override / Unity 消息方法），分发时不再算它的实现。
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class AirHRPatchDispatchAttribute : Attribute
    {
        public readonly string Target;
        public bool Removed;

        public AirHRPatchDispatchAttribute(string target)
        {
            Target = target;
        }
    }

    /// <summary>每个补丁程序集一个：补丁引用的原方法（MethodBase 静态字段）、非虚调用桩、分发函数。不参与版本链。</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class AirHRPatchSupportAttribute : Attribute
    {
    }
}
