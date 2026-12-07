// 跨文件回归用例：和 NewMembers.cs 一起跑，这里用到的都是 NewMembers.cs 给 Sample 新增的成员。
// dotnet AirHotReload.Server.dll <config.json> --once NewMembers.cs CrossFile.cs
namespace Air.HotReload.TestTarget
{
    public static class CrossFileUser
    {
        public static string Use()
        {
            var s = SampleProbe.Instance;
            s.AutoProp += 1;
            var nested = new Sample.AddedNested { X = Sample.AddedConst };
            return s.UseAll() + Sample.StaticAuto + nested.Twice() + AddedTop.Create().Read();
        }
    }
}
