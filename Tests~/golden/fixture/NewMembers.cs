#pragma checksum "<pkg>/TestTarget\Fixtures~\NewMembers.cs" "{8829d00f-11b8-4213-878b-770e8597ac16}" "5B99D617A875EF2698319C0AECC0D6476E924D7B7E47BD01A9B94850C873C502"
#line hidden
using System;

// 服务端回归用例：Unity 不编译 ~ 目录，服务端把它当成 Play 中新建的文件（向上找到 TestTarget 的 asmdef）。
// dotnet AirHotReload.Server.dll <config.json> --once <本文件>，补丁源码在 config 同目录 patch_<n>/
namespace Air.HotReload.TestTarget
{
    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Sample))]
    public static partial class Sample__HR
    {
        private static int __hr_init_m_Added() => 
#line (9,23)-(9,23) 23 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                      3;
#line hidden
        private static int __hr_init_AutoProp() => 
#line (13,45)-(13,45) 45 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                            4;
#line hidden
        private static int __hr_get_Computed(global::Air.HotReload.TestTarget.Sample __self) => 
#line (15,31)-(15,41) 31 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                              global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added) * 2;
#line hidden
        private static void __hr_set_Computed(global::Air.HotReload.TestTarget.Sample __self, int value) => 
#line (15,51)-(15,69) 51 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                                  global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added) = value / 2;
#line hidden
        private static int __hr_get_StaticComputed() => 
#line (16,38)-(16,57) 38 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                     global::Air.HotReload.AirHRFieldStore<int>.Static("Air.HotReload.TestTarget.Sample::s_Added", null) + ((int)(7));
#line hidden
        public class AddedNested
        {
            public int X;
            public int Twice() => 
#line (23,35)-(23,39) 35 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                  X * 2;
#line hidden
        }

        private static string AddedMethod(global::Air.HotReload.TestTarget.Sample __self, int a) => 
#line (26,38)-(26,66) 38 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                     "m" + (a + __self.m_Count + global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added));
#line hidden
        private static string AddedStatic() => 
#line (28,40)-(28,53) 40 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                       "s" + global::Air.HotReload.TestTarget.Sample.s_Static;
#line hidden
        private static T AddedGeneric<T>(global::Air.HotReload.TestTarget.Sample __self, T v) => 
#line (30,35)-(30,35) 35 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                  v;
#line hidden
        private static string UseAll(global::Air.HotReload.TestTarget.Sample __self)
#line (33,9)-(33,9) 9 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
        {
#line (34,13)-(34,26) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.TestTarget.Sample__HR.__hr_set_Computed(__self, 10);
#line (35,13)-(35,26) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.TestTarget.Sample__HR.__hr_set_Computed(__self, global::Air.HotReload.TestTarget.Sample__HR.__hr_get_Computed(__self) + (2));
#line (36,13)-(36,23) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.TestTarget.Sample__HR.__hr_set_Computed(__self, global::Air.HotReload.TestTarget.Sample__HR.__hr_get_Computed(__self) + 1);
#line (37,13)-(37,26) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::AutoProp", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_AutoProp) += 1;
#line (38,13)-(38,37) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.AirHRFieldStore<int>.Static("Air.HotReload.TestTarget.Sample::s_Added", null) = global::Air.HotReload.TestTarget.Sample__HR.__hr_get_StaticComputed();
#line (39,13)-(39,29) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.AirHRFieldStore<string>.Static("Air.HotReload.TestTarget.Sample::StaticAuto", null) = "x";
#line (40,13)-(40,43) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.AirHRFieldStore<global::System.Action<int>>.Ref(__self, "Air.HotReload.TestTarget.Sample::AddedEvent", null) += v =>
#line (40,32)-(40,42) 32 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                               global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::m_Added", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_m_Added) = v;
#line (41,13)-(41,34) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.AirHRFieldStore<global::System.Action<int>>.Ref(__self, "Air.HotReload.TestTarget.Sample::AddedEvent", null)?.Invoke(9);
#line (42,13)-(42,33) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            global::Air.HotReload.AirHRRuntime.EventField<global::System.Action<string>>(__self, typeof(global::Air.HotReload.TestTarget.Sample), "Changed")?.Invoke("c");
#line (43,13)-(43,46) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            Func<int, string> f = (__a0) => global::Air.HotReload.TestTarget.Sample__HR.AddedMethod(__self, __a0);
#line (44,13)-(44,53) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            var n = new global::Air.HotReload.TestTarget.Sample__HR.AddedNested { X = global::Air.HotReload.TestTarget.Sample__HR.__hr_get_Computed(__self) };
#line (45,13)-(45,39) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            var t = new global::Air.HotReload.TestTarget.AddedTop(__self);
#line (46,13)-(46,178) 13 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
            return global::Air.HotReload.TestTarget.Sample__HR.AddedMethod(__self, 1) + global::Air.HotReload.TestTarget.Sample__HR.AddedGeneric(__self, 2) + global::Air.HotReload.TestTarget.Sample__HR.AddedGeneric<string>(__self, "g") + global::Air.HotReload.TestTarget.Sample__HR.AddedStatic() + f(2) + n.Twice() + t.Read() + global::Air.HotReload.AirHRFieldStore<int>.Ref(__self, "Air.HotReload.TestTarget.Sample::AutoProp", global::Air.HotReload.TestTarget.Sample__HR.__hr_init_AutoProp) + ((int)(7)) + global::Air.HotReload.AirHRFieldStore<string>.Static("Air.HotReload.TestTarget.Sample::StaticAuto", null) + __self.Twice();
#line (47,9)-(47,9) 9 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
        }
#line hidden
    }

    public class AddedTop
    {
        readonly global::Air.HotReload.TestTarget.Sample m_Owner;
        public AddedTop(global::Air.HotReload.TestTarget.Sample owner) => 
#line (54,42)-(54,56) 42 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                         m_Owner = owner;
#line hidden
        public string Read() => 
#line (56,33)-(56,63) 33 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                m_Owner.Value() + m_Owner.Ext();
#line hidden
        public static global::Air.HotReload.TestTarget.AddedTop Create() => 
#line (58,44)-(58,77) 44 "<pkg>/TestTarget\Fixtures~\NewMembers.cs"
                                           new global::Air.HotReload.TestTarget.AddedTop(global::Air.HotReload.TestTarget.SampleProbe.Instance);
#line hidden
    }
}
