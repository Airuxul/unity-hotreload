using System;

// 服务端回归用例：Unity 不编译 ~ 目录，服务端把它当成 Play 中新建的文件（向上找到 TestTarget 的 asmdef）。
// dotnet AirHotReload.Server.dll <config.json> --once <本文件>，补丁源码在 config 同目录 patch_<n>/
namespace Air.HotReload.TestTarget
{
    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Sample))]
    public static partial class Sample__HR
    {
        private static int __hr_init_m_Added() => 3;
        private static int __hr_init_AutoProp() => 4;
        private static int __hr_get_Computed(global::Air.HotReload.TestTarget.Sample __self) => global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added) * 2;
        private static void __hr_set_Computed(global::Air.HotReload.TestTarget.Sample __self, int value) => global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added) = value / 2;
        private static int __hr_get_StaticComputed() => global::Air.HotReload.AirHRFieldStore<int>.Static("Air.HotReload.TestTarget.Sample::s_Added", null) + ((int)(7));
        public class AddedNested
        {
            public int X;
            public int Twice() => X * 2;
        }

        private static string AddedMethod(global::Air.HotReload.TestTarget.Sample __self, int a) => "m" + (a + __self.m_Count + global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added));
        private static string AddedStatic() => "s" + global::Air.HotReload.TestTarget.Sample.s_Static;
        private static T AddedGeneric<T>(global::Air.HotReload.TestTarget.Sample __self, T v) => v;
        private static string UseAll(global::Air.HotReload.TestTarget.Sample __self)
        {
            global::Air.HotReload.TestTarget.Sample__HR.__hr_set_Computed(__self, 10);
            global::Air.HotReload.TestTarget.Sample__HR.__hr_set_Computed(__self, global::Air.HotReload.TestTarget.Sample__HR.__hr_get_Computed(__self) + (2));
            global::Air.HotReload.TestTarget.Sample__HR.__hr_set_Computed(__self, global::Air.HotReload.TestTarget.Sample__HR.__hr_get_Computed(__self) + 1);
            global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::AutoProp", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_AutoProp) += 1;
            global::Air.HotReload.AirHRFieldStore<int>.Static("Air.HotReload.TestTarget.Sample::s_Added", null) = global::Air.HotReload.TestTarget.Sample__HR.__hr_get_StaticComputed();
            global::Air.HotReload.AirHRFieldStore<string>.Static("Air.HotReload.TestTarget.Sample::StaticAuto", null) = "x";
            global::Air.HotReload.AirHRFieldStore<global::System.Action<int>>.Ref(__self, "Air.HotReload.TestTarget.Sample::AddedEvent", null) += v => global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added) = v;
            global::Air.HotReload.AirHRFieldStore<global::System.Action<int>>.Ref(__self, "Air.HotReload.TestTarget.Sample::AddedEvent", null)?.Invoke(9);
            global::Air.HotReload.AirHRRuntime.EventField<global::System.Action<string>>(__self, typeof(global::Air.HotReload.TestTarget.Sample), "Changed")?.Invoke("c");
            Func<int, string> f = (__a0) => global::Air.HotReload.TestTarget.Sample__HR.AddedMethod(__self, __a0);
            var n = new global::Air.HotReload.TestTarget.Sample__HR.AddedNested
            {
                X = global::Air.HotReload.TestTarget.Sample__HR.__hr_get_Computed(__self)
            };
            var t = new global::Air.HotReload.TestTarget.AddedTop(__self);
            return global::Air.HotReload.TestTarget.Sample__HR.AddedMethod(__self, 1) + global::Air.HotReload.TestTarget.Sample__HR.AddedGeneric(__self, 2) + global::Air.HotReload.TestTarget.Sample__HR.AddedGeneric<string>(__self, "g") + global::Air.HotReload.TestTarget.Sample__HR.AddedStatic() + f(2) + n.Twice() + t.Read() + global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::AutoProp", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_AutoProp) + ((int)(7)) + global::Air.HotReload.AirHRFieldStore<string>.Static("Air.HotReload.TestTarget.Sample::StaticAuto", null) + __self.Twice();
        }
    }

    public class AddedTop
    {
        readonly global::Air.HotReload.TestTarget.Sample m_Owner;
        public AddedTop(global::Air.HotReload.TestTarget.Sample owner) => m_Owner = owner;
        public string Read() => m_Owner.Value() + m_Owner.Ext();
        public static global::Air.HotReload.TestTarget.AddedTop Create() => new global::Air.HotReload.TestTarget.AddedTop(global::Air.HotReload.TestTarget.SampleProbe.Instance);
    }
}