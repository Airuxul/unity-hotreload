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

    // 虚调用：Play 中给 Puppy / Cat 加 override、删掉 Dog 的 override
    public class Animal
    {
        public virtual string Speak() => "animal";

        public virtual string Kind => "a";
    }

    public class Dog : Animal
    {
        public override string Speak() => "dog+" + base.Speak();
    }

    public class Puppy : Dog
    {
    }

    public class Cat : Animal
    {
    }

    // 构造函数与字段初始值
    public class Counter
    {
        readonly int m_Start = 1;

        public int Value;

        public string Label { get; } = "c1";

        public Counter()
        {
            Value = m_Start;
        }
    }

    public struct Vec
    {
        public int X;

        public int Scaled() => X * 2;
    }

    // Unity 消息方法：Play 中删掉 Update，计数应停住
    public class Ticker : UnityEngine.MonoBehaviour
    {
        public int Count;

        void Update()
        {
            Count++;
        }
    }

    public interface IGreeter
    {
        string Greet();
    }

    public class Greeter : IGreeter
    {
        string IGreeter.Greet() => "hi";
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
                "Speak=" + string.Join(",", new Animal().Speak(), new Dog().Speak(), new Puppy().Speak(), new Cat().Speak()),
                "Kind=" + string.Join(",", new Animal().Kind, new Cat().Kind),
                "Counter=" + new Counter().Value + "/" + new Counter().Label,
                "Vec=" + new Vec { X = 5 }.Scaled(),
                "Greet=" + ((IGreeter)new Greeter()).Greet(),
            };
            return string.Join("\n", r);
        }

        static object First(IEnumerator e) => e.MoveNext() ? e.Current : null;
    }
}
