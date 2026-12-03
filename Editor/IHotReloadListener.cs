using System.Collections.Generic;
using System.Reflection;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 补丁应用后的回调。实现类需要有无参构造函数，放在任意编辑器程序集里即可被发现。
    /// 回调在主线程、补丁生效之后执行。
    /// </summary>
    public interface IHotReloadListener
    {
        void OnPatchApplied(PatchInfo patch);
    }

    public sealed class PatchInfo
    {
        public int Id;
        public string Assembly;
        public string[] Files;
        public string[] Warnings;
        public long CompileMs;
        public long ApplyMs;

        /// <summary>本次被替换的原方法（含之前补丁里仍然生效、这次重新指向新补丁的方法）。</summary>
        public List<MethodBase> PatchedMethods = new List<MethodBase>();

        /// <summary>本次恢复成原实现的方法（源码改回了 baseline）。</summary>
        public List<MethodBase> RestoredMethods = new List<MethodBase>();
    }
}
