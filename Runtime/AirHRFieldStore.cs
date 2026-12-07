using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Air.HotReload
{
    /// <summary>
    /// 热更新增字段的存储。CLR 不能给已加载的类型加字段，补丁代码里对新字段的读写都被改写成这里的调用。
    /// 实例字段挂在 ConditionalWeakTable 上，宿主对象被回收后值随之释放。
    /// </summary>
    public static class AirHRFieldStore<T>
    {
        sealed class Box
        {
            public T Value;
        }

        static readonly Dictionary<string, ConditionalWeakTable<object, Box>> s_Instance = new Dictionary<string, ConditionalWeakTable<object, Box>>();
        static readonly Dictionary<string, Box> s_Static = new Dictionary<string, Box>();
        static readonly object s_Lock = new object();

        public static ref T Ref(object owner, string key, Func<T> init)
        {
            if (owner == null) throw new NullReferenceException("[AirHotReload] 新增字段 " + key + " 的宿主对象为 null");

            Box box;
            lock (s_Lock)
            {
                if (!s_Instance.TryGetValue(key, out var table))
                {
                    table = new ConditionalWeakTable<object, Box>();
                    s_Instance.Add(key, table);
                }

                if (!table.TryGetValue(owner, out box))
                {
                    box = new Box { Value = init != null ? init() : default };
                    table.Add(owner, box);
                }
            }

            return ref box.Value;
        }

        public static ref T Static(string key, Func<T> init)
        {
            Box box;
            lock (s_Lock)
            {
                if (!s_Static.TryGetValue(key, out box))
                {
                    box = new Box { Value = init != null ? init() : default };
                    s_Static.Add(key, box);
                }
            }

            return ref box.Value;
        }
    }
}
