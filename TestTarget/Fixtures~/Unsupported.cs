using System;

// 服务端回归用例：不支持的新增成员应逐个告警，其余照常出补丁。用法同 NewMembers.cs
namespace Air.HotReload.TestTarget
{
    public partial class Sample
    {
        public int this[int i] => i;

        public event Action Custom
        {
            add { }
            remove { }
        }

        public override string ToString() => "sample";

        public int Supported() => m_Count;
    }
}
