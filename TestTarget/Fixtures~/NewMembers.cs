using System;

// 服务端回归用例：Unity 不编译 ~ 目录，服务端把它当成 Play 中新建的文件（向上找到 TestTarget 的 asmdef）。
// dotnet AirHotReload.Server.dll <config.json> --once <本文件>，补丁源码在 config 同目录 patch_<n>/
namespace Air.HotReload.TestTarget
{
    public partial class Sample
    {
        int m_Added = 3;
        static int s_Added;
        public const int AddedConst = 7;

        public int AutoProp { get; set; } = 4;
        public static string StaticAuto { get; set; }
        int Computed { get => m_Added * 2; set => m_Added = value / 2; }
        static int StaticComputed => s_Added + AddedConst;

        public event Action<int> AddedEvent;

        public class AddedNested
        {
            public int X;
            public int Twice() => X * 2;
        }

        string AddedMethod(int a) => "m" + (a + m_Count + m_Added);

        static string AddedStatic() => "s" + s_Static;

        T AddedGeneric<T>(T v) => v;

        public string UseAll()
        {
            Computed = 10;
            Computed += 2;
            Computed++;
            AutoProp += 1;
            s_Added = StaticComputed;
            StaticAuto = "x";
            AddedEvent += v => m_Added = v;
            AddedEvent?.Invoke(9);
            Changed?.Invoke("c");
            Func<int, string> f = AddedMethod;
            var n = new AddedNested { X = Computed };
            var t = new AddedTop(this);
            return AddedMethod(1) + AddedGeneric(2) + AddedGeneric<string>("g") + AddedStatic() + f(2) + n.Twice() + t.Read() + AutoProp + AddedConst + StaticAuto + this.Twice();
        }
    }

    public class AddedTop
    {
        readonly Sample m_Owner;

        public AddedTop(Sample owner) => m_Owner = owner;

        public string Read() => m_Owner.Value() + m_Owner.Ext();

        public static AddedTop Create() => new AddedTop(SampleProbe.Instance);
    }
}
