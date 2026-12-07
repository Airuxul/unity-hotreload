using System;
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
        void OnPatchApplied(AirHRPatchInfo patch);
    }

    public sealed class AirHRPatchInfo
    {
        public int Id;
        public string Assembly;
        public string[] Files = Array.Empty<string>();
        public long CompileMs;
        public long ApplyMs;

        /// <summary>没生效的改动及原因（kind 见 AirHRNoticeKinds）。</summary>
        public AirHRNotice[] Notices = Array.Empty<AirHRNotice>();

        /// <summary>本轮保存的文件里声明的类型全名（Type.FullName 格式）。含只改了字段初始值等没有方法被替换的类型。</summary>
        public string[] ChangedTypes = Array.Empty<string>();

        /// <summary>补丁里的新增类型（每个补丁一份新的 Type）。</summary>
        public List<Type> NewTypes = new List<Type>();

        /// <summary>本次被替换的原方法（含之前补丁里仍然生效、这次重新指向新补丁的方法）。</summary>
        public List<MethodBase> PatchedMethods = new List<MethodBase>();

        /// <summary>本次恢复成原实现的方法（源码改回了 baseline）。</summary>
        public List<MethodBase> RestoredMethods = new List<MethodBase>();
    }
}
