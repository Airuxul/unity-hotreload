using System;
using System.Collections;
using System.Collections.Generic;

// 热更自测目标：Play 中改这里的代码，再用 SampleProbe.Run() 查看结果。
namespace Air.HotReload.TestTarget
{
    public class SampleBase
    {
        protected int m_BaseValue = 10;

        public virtual string Describe() => "base";
    }

    public partial class Sample : SampleBase
    {
        public class Inner
        {
            public int Id;
        }

        static int s_Static = 100;

        int m_Count = 1;

        int m_NewField = 5;

        public event Action<string> Changed;

        public int Prop => 2;

        public string Value() => "v2:" + NewMethod() + "/" + m_NewField;

        string NewMethod()
        {
            m_NewField++;
            return "n" + m_Count + m_BaseValue;
        }

        public int PrivateAccess() => m_Count + s_Static + 1000;

        public override string Describe() => "sample2:" + base.Describe();

        public int Lambda()
        {
            Func<int, int> f = x => x + m_Count + 10;
            return f(1);
        }

        public IEnumerator Routine()
        {
            yield return "r2";
        }

        public string Partial() => PartialPart();

        public string FireEvent()
        {
            string got = null;
            Action<string> handler = s => got = s;
            Changed += handler;
            Changed?.Invoke("e2");
            Changed -= handler;
            return got;
        }

        public int MakeInner() => new Inner { Id = 2 }.Id;

        public static string StaticValue() => "s2:" + s_Static;

        public int Ext() => this.Twice() + 100;
    }

    public static class SampleExt
    {
        public static int Twice(this Sample s) => 2;
    }

    public static class SampleProbe
    {
        public static readonly Sample Instance = new Sample();

        public static string Run()
        {
            var s = Instance;
            var r = new List<string>
            {
                "Value=" + s.Value(),
                "PrivateAccess=" + s.PrivateAccess(),
                "Describe=" + s.Describe(),
                "Lambda=" + s.Lambda(),
                "Routine=" + First(s.Routine()),
                "Partial=" + s.Partial(),
                "FireEvent=" + s.FireEvent(),
                "MakeInner=" + s.MakeInner(),
                "StaticValue=" + Sample.StaticValue(),
                "Ext=" + s.Ext(),
                "Prop=" + s.Prop,
            };
            return string.Join("\n", r);
        }

        static object First(IEnumerator e) => e.MoveNext() ? e.Current : null;
    }
}
