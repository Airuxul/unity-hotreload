using System;
using System.Collections.Generic;
using System.Reflection;

namespace Air.HotReload
{
    /// <summary>补丁代码调用的辅助函数，由服务端改写器生成调用，不给业务代码直接用。</summary>
    public static class HR
    {
        static readonly Dictionary<(Type, string), FieldInfo> s_EventFields = new Dictionary<(Type, string), FieldInfo>();

        // field-like event 在声明类外部只能 += / -=，补丁类在外部，读委托只能走反射取后备字段
        public static T EventField<T>(object owner, Type declaringType, string name) where T : class
        {
            FieldInfo field;
            lock (s_EventFields)
            {
                if (!s_EventFields.TryGetValue((declaringType, name), out field))
                {
                    field = declaringType.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    s_EventFields.Add((declaringType, name), field);
                }
            }

            if (field == null) throw new MissingFieldException(declaringType.FullName, name);
            return (T)field.GetValue(field.IsStatic ? null : owner);
        }
    }
}
