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
        private static string Describe(global::Air.HotReload.TestTarget.SampleBase __self) => "base";
        private static void __hr_fields_0(global::Air.HotReload.TestTarget.SampleBase __self)
        {
            __self.m_BaseValue = 10;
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
        private static int __hr_get_Prop(global::Air.HotReload.TestTarget.Sample __self) => 2;
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Value(global::Air.HotReload.TestTarget.Sample __self) => "v2:" + __self.NewMethod() + "/" + __self.m_NewField;
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string NewMethod(global::Air.HotReload.TestTarget.Sample __self)
        {
            __self.m_NewField++;
            return "n" + __self.m_Count + __self.m_BaseValue;
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int PrivateAccess(global::Air.HotReload.TestTarget.Sample __self) => __self.m_Count + global::Air.HotReload.TestTarget.Sample.s_Static + 1000;
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Describe(global::Air.HotReload.TestTarget.Sample __self) => "sample2:" + global::Air.HotReload.Generated.__HR_Support.__hr_call0(__self);
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Lambda(global::Air.HotReload.TestTarget.Sample __self)
        {
            Func<int, int> f = x => x + __self.m_Count + 10;
            return f(1);
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static IEnumerator Routine(global::Air.HotReload.TestTarget.Sample __self)
        {
            yield return "r2";
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Partial(global::Air.HotReload.TestTarget.Sample __self) => __self.PartialPart();
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string FireEvent(global::Air.HotReload.TestTarget.Sample __self)
        {
            string got = null;
            Action<string> handler = s => got = s;
            __self.Changed += handler;
            global::Air.HotReload.AirHRRuntime.EventField<global::System.Action<string>>(__self, typeof(global::Air.HotReload.TestTarget.Sample), "Changed")?.Invoke("e2");
            __self.Changed -= handler;
            return got;
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int MakeInner(global::Air.HotReload.TestTarget.Sample __self) => new global::Air.HotReload.TestTarget.Sample.Inner
        {
            Id = 2
        }.Id;
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string StaticValue() => "s2:" + global::Air.HotReload.TestTarget.Sample.s_Static;
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Ext(global::Air.HotReload.TestTarget.Sample __self) => __self.Twice() + 100;
        private static void __hr_fields_0(global::Air.HotReload.TestTarget.Sample __self)
        {
            __self.m_Count = 1;
            __self.m_NewField = 5;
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
        private static int Twice(global::Air.HotReload.TestTarget.Sample s) => 2;
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Animal))]
    public static partial class Animal__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Speak(global::Air.HotReload.TestTarget.Animal __self) => "animal";
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string __hr_get_Kind(global::Air.HotReload.TestTarget.Animal __self) => "a";
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Dog))]
    public static partial class Dog__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Speak(global::Air.HotReload.TestTarget.Dog __self) => "dog+" + global::Air.HotReload.Generated.__HR_Support.__hr_call2(__self);
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Counter))]
    public static partial class Counter__HR
    {
        private static void __hr_fields_0(global::Air.HotReload.TestTarget.Counter __self)
        {
            global::Air.HotReload.AirHRRuntime.Writable(in __self.m_Start) = 1;
            global::Air.HotReload.AirHRRuntime.SetField(__self, typeof(global::Air.HotReload.TestTarget.Counter), "<Label>k__BackingField", (string)("c1"));
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static void __hr_ctor(global::Air.HotReload.TestTarget.Counter __self)
        {
            __hr_fields_0(__self);
            __self.Value = __self.m_Start;
        }
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Vec))]
    public static partial class Vec__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static int Scaled(ref global::Air.HotReload.TestTarget.Vec __self) => __self.X * 2;
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Ticker))]
    public static partial class Ticker__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static void Update(global::Air.HotReload.TestTarget.Ticker __self)
        {
            __self.Count++;
        }
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.Greeter))]
    public static partial class Greeter__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string __hr_explicit_Air_HotReload_TestTarget_IGreeter_Greet(global::Air.HotReload.TestTarget.Greeter __self) => "hi";
    }

    [global::Air.HotReload.AirHRPatchOf(typeof(global::Air.HotReload.TestTarget.SampleProbe))]
    public static partial class SampleProbe__HR
    {
        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static string Run()
        {
            var s = global::Air.HotReload.TestTarget.SampleProbe.Instance;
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
                "Vec=" + new global::Air.HotReload.TestTarget.Vec
                {
                    X = 5
                }.Scaled(),
                "Greet=" + ((global::Air.HotReload.TestTarget.IGreeter)new global::Air.HotReload.TestTarget.Greeter()).Greet(),
            };
            return string.Join("\n", r);
        }

        [global::Air.HotReload.AirHRPatchMethod(0xTOKEN)]
        private static object First(IEnumerator e) => e.MoveNext() ? e.Current : null;
    }
}