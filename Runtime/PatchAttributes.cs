using System;

namespace Air.HotReload
{
    /// <summary>补丁类型对应的原类型，由服务端生成，Unity 侧据此定位原方法。</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class PatchOfAttribute : Attribute
    {
        public readonly Type Original;

        public PatchOfAttribute(Type original)
        {
            Original = original;
        }
    }

    /// <summary>补丁方法替换的原方法（原程序集里的 metadata token）。</summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, Inherited = false)]
    public sealed class PatchMethodAttribute : Attribute
    {
        public readonly int OriginalToken;

        public PatchMethodAttribute(int originalToken)
        {
            OriginalToken = originalToken;
        }
    }
}
