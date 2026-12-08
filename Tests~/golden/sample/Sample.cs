#pragma checksum "<pkg>/TestTarget\Sample.cs" "{8829d00f-11b8-4213-878b-770e8597ac16}" "AFA570108900B01ECA317B62CA85482B4F360322CB3885E289C136942E076ED2"
#line hidden
using System;
using System.Collections;
using System.Collections.Generic;

// 热更自测目标：Play 中改这里的代码，再用 SampleProbe.Run() 查看结果。
namespace Air.HotReload.TestTarget
{
    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.SampleBase))]
    public static partial class SampleBase__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Describe(global::Air.HotReload.TestTarget.SampleBase __self) => 
#line (12,45)-(12,50) 45 "<pkg>/TestTarget\Sample.cs"
                                            "base";
#line hidden
        private static void __hr_fields_0(global::Air.HotReload.TestTarget.SampleBase __self)
        {
#line (10,9)-(10,39) 9 "<pkg>/TestTarget\Sample.cs"
        __self.m_BaseValue = 10;
#line hidden
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static void __hr_ctor(global::Air.HotReload.TestTarget.SampleBase __self)
        {
            __hr_fields_0(__self);
        }
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Sample))]
    public static partial class Sample__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int __hr_get_Prop(global::Air.HotReload.TestTarget.Sample __self) => 
#line (30,28)-(30,28) 28 "<pkg>/TestTarget\Sample.cs"
                           2;
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Value(global::Air.HotReload.TestTarget.Sample __self) => 
#line (32,34)-(32,71) 34 "<pkg>/TestTarget\Sample.cs"
                                 "v2:" + __self.NewMethod() + "/" + __self.m_NewField;
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string NewMethod(global::Air.HotReload.TestTarget.Sample __self)
#line (35,9)-(35,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line (36,13)-(36,25) 13 "<pkg>/TestTarget\Sample.cs"
            __self.m_NewField++;
#line (37,13)-(37,47) 13 "<pkg>/TestTarget\Sample.cs"
            return "n" + __self.m_Count + __self.m_BaseValue;
#line (38,9)-(38,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int PrivateAccess(global::Air.HotReload.TestTarget.Sample __self) => 
#line (40,39)-(40,63) 39 "<pkg>/TestTarget\Sample.cs"
                                      __self.m_Count + global::Air.HotReload.TestTarget.Sample.s_Static + 1000;
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Describe(global::Air.HotReload.TestTarget.Sample __self) => 
#line (42,46)-(42,73) 46 "<pkg>/TestTarget\Sample.cs"
                                             "sample2:" + global::Air.HotReload.Generated.__HR_Support.__hr_call0(__self);
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Lambda(global::Air.HotReload.TestTarget.Sample __self)
#line (45,9)-(45,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line (46,13)-(46,53) 13 "<pkg>/TestTarget\Sample.cs"
            Func<int, int> f = x =>
#line (46,37)-(46,52) 37 "<pkg>/TestTarget\Sample.cs"
                                    x + __self.m_Count + 10;
#line (47,13)-(47,24) 13 "<pkg>/TestTarget\Sample.cs"
            return f(1);
#line (48,9)-(48,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static IEnumerator Routine(global::Air.HotReload.TestTarget.Sample __self)
#line (51,9)-(51,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line (52,13)-(52,30) 13 "<pkg>/TestTarget\Sample.cs"
            yield return "r2";
#line (53,9)-(53,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Partial(global::Air.HotReload.TestTarget.Sample __self) => 
#line (55,36)-(55,48) 36 "<pkg>/TestTarget\Sample.cs"
                                   __self.PartialPart();
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string FireEvent(global::Air.HotReload.TestTarget.Sample __self)
#line (58,9)-(58,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line (59,13)-(59,30) 13 "<pkg>/TestTarget\Sample.cs"
            string got = null;
#line (60,13)-(60,50) 13 "<pkg>/TestTarget\Sample.cs"
            Action<string> handler = s =>
#line (60,43)-(60,49) 43 "<pkg>/TestTarget\Sample.cs"
                                          got = s;
#line (61,13)-(61,31) 13 "<pkg>/TestTarget\Sample.cs"
            __self.Changed += handler;
#line (62,13)-(62,34) 13 "<pkg>/TestTarget\Sample.cs"
            global::Air.HotReload.AirHRRuntime.EventField<global::System.Action<string>>(__self, typeof(global::Air.HotReload.TestTarget.Sample), "Changed")?.Invoke("e2");
#line (63,13)-(63,31) 13 "<pkg>/TestTarget\Sample.cs"
            __self.Changed -= handler;
#line (64,13)-(64,23) 13 "<pkg>/TestTarget\Sample.cs"
            return got;
#line (65,9)-(65,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int MakeInner(global::Air.HotReload.TestTarget.Sample __self) => 
#line (67,35)-(67,57) 35 "<pkg>/TestTarget\Sample.cs"
                                  new global::Air.HotReload.TestTarget.Sample.Inner { Id = 2 }.Id;
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string StaticValue() => 
#line (69,47)-(69,62) 47 "<pkg>/TestTarget\Sample.cs"
                                              "s2:" + global::Air.HotReload.TestTarget.Sample.s_Static;
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Ext(global::Air.HotReload.TestTarget.Sample __self) => 
#line (71,29)-(71,46) 29 "<pkg>/TestTarget\Sample.cs"
                            __self.Twice() + 100;
#line hidden
        private static void __hr_fields_0(global::Air.HotReload.TestTarget.Sample __self)
        {
#line (24,9)-(24,24) 9 "<pkg>/TestTarget\Sample.cs"
        __self.m_Count = 1;
#line (26,9)-(26,27) 9 "<pkg>/TestTarget\Sample.cs"
        __self.m_NewField = 5;
#line hidden
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static void __hr_ctor(global::Air.HotReload.TestTarget.Sample __self)
        {
            __hr_fields_0(__self);
            global::Air.HotReload.Generated.__HR_Support.__hr_call1(__self);
        }
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.SampleExt))]
    public static partial class SampleExt__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Twice(global::Air.HotReload.TestTarget.Sample s) => 
#line (76,51)-(76,51) 51 "<pkg>/TestTarget\Sample.cs"
                                                  2;
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Animal))]
    public static partial class Animal__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Speak(global::Air.HotReload.TestTarget.Animal __self) => 
#line (82,42)-(82,49) 42 "<pkg>/TestTarget\Sample.cs"
                                         "animal";
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string __hr_get_Kind(global::Air.HotReload.TestTarget.Animal __self) => 
#line (84,39)-(84,41) 39 "<pkg>/TestTarget\Sample.cs"
                                      "a";
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Dog))]
    public static partial class Dog__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Speak(global::Air.HotReload.TestTarget.Dog __self) => 
#line (89,43)-(89,63) 43 "<pkg>/TestTarget\Sample.cs"
                                          "dog+" + global::Air.HotReload.Generated.__HR_Support.__hr_call2(__self);
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Counter))]
    public static partial class Counter__HR
    {
        private static void __hr_fields_0(global::Air.HotReload.TestTarget.Counter __self)
        {
#line (103,9)-(103,33) 9 "<pkg>/TestTarget\Sample.cs"
        global::Air.HotReload.AirHRRuntime.Writable(in __self.m_Start) = 1;
#line (107,40)-(107,43) 40 "<pkg>/TestTarget\Sample.cs"
                                       global::Air.HotReload.AirHRRuntime.SetField(__self, typeof(global::Air.HotReload.TestTarget.Counter), "<Label>k__BackingField", (string)("c1"));
#line hidden
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static void __hr_ctor(global::Air.HotReload.TestTarget.Counter __self)
#line (110,9)-(110,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line hidden
            __hr_fields_0(__self);
#line (109,9)-(109,24) 9 "<pkg>/TestTarget\Sample.cs"
        ;
#line (111,13)-(111,28) 13 "<pkg>/TestTarget\Sample.cs"
            __self.Value = __self.m_Start;
#line (112,9)-(112,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Vec))]
    public static partial class Vec__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Scaled(ref global::Air.HotReload.TestTarget.Vec __self) => 
#line (119,32)-(119,36) 32 "<pkg>/TestTarget\Sample.cs"
                               __self.X * 2;
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Ticker))]
    public static partial class Ticker__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static void Update(global::Air.HotReload.TestTarget.Ticker __self)
#line (128,9)-(128,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line (129,13)-(129,20) 13 "<pkg>/TestTarget\Sample.cs"
            __self.Count++;
#line (130,9)-(130,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Greeter))]
    public static partial class Greeter__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string __hr_explicit_Air_HotReload_TestTarget_IGreeter_Greet(global::Air.HotReload.TestTarget.Greeter __self) => 
#line (140,36)-(140,39) 36 "<pkg>/TestTarget\Sample.cs"
                                   "hi";
#line hidden
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.SampleProbe))]
    public static partial class SampleProbe__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Run()
#line (148,9)-(148,9) 9 "<pkg>/TestTarget\Sample.cs"
        {
#line (149,13)-(149,29) 13 "<pkg>/TestTarget\Sample.cs"
            var s = global::Air.HotReload.TestTarget.SampleProbe.Instance;
#line (150,13)-(168,14) 13 "<pkg>/TestTarget\Sample.cs"
            var r = new List<string>
            {
                "Value=" + s.Value(),
                "PrivateAccess=" + s.PrivateAccess(),
                "Describe=" + s.Describe(),
                "Lambda=" + s.Lambda(),
                "Routine=" + global::Air.HotReload.TestTarget.SampleProbe.First(s.Routine()),
                "Partial=" + s.Partial(),
                "FireEvent=" + s.FireEvent(),
                "MakeInner=" + s.MakeInner(),
                "StaticValue=" + global::Air.HotReload.TestTarget.Sample.StaticValue(),
                "Ext=" + s.Ext(),
                "Prop=" + s.Prop,
                "Speak=" + string.Join(",", new global::Air.HotReload.TestTarget.Animal().Speak(), new global::Air.HotReload.TestTarget.Dog().Speak(), new global::Air.HotReload.TestTarget.Puppy().Speak(), new global::Air.HotReload.TestTarget.Cat().Speak()),
                "Kind=" + string.Join(",", new global::Air.HotReload.TestTarget.Animal().Kind, new global::Air.HotReload.TestTarget.Cat().Kind),
                "Counter=" + new global::Air.HotReload.TestTarget.Counter().Value + "/" + new global::Air.HotReload.TestTarget.Counter().Label,
                "Vec=" + new global::Air.HotReload.TestTarget.Vec { X = 5 }.Scaled(),
                "Greet=" + ((global::Air.HotReload.TestTarget.IGreeter)new global::Air.HotReload.TestTarget.Greeter()).Greet(),
            };
#line (169,13)-(169,40) 13 "<pkg>/TestTarget\Sample.cs"
            return string.Join("\n", r);
#line (170,9)-(170,9) 9 "<pkg>/TestTarget\Sample.cs"
        }
#line hidden
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static object First(IEnumerator e) => 
#line (172,47)-(172,77) 47 "<pkg>/TestTarget\Sample.cs"
                                              e.MoveNext() ? e.Current : null;
#line hidden
    }
}
