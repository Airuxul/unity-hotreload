#line hidden
namespace Air.HotReload.Generated
{
    [global::Air.HotReload.AirHRPatchSupport]
    public static unsafe class __HR_Support
    {
        public static readonly global::System.Reflection.MethodBase __hr_m0 = global::Air.HotReload.AirHRRuntime.Method(typeof(global::Air.HotReload.TestTarget.SampleBase), "Describe");
        private static string __hr_call0(global::Air.HotReload.TestTarget.SampleBase __self) => ((delegate*<global::Air.HotReload.TestTarget.SampleBase, string> )global::Air.HotReload.AirHRRuntime.Base(typeof(global::Air.HotReload.TestTarget.Sample), __hr_m0))(__self);
        public static readonly global::System.Reflection.MethodBase __hr_m1 = global::Air.HotReload.AirHRRuntime.Method(typeof(global::Air.HotReload.TestTarget.SampleBase), ".ctor");
        private static void __hr_call1(global::Air.HotReload.TestTarget.SampleBase __self) => ((delegate*<global::Air.HotReload.TestTarget.SampleBase, void> )global::Air.HotReload.AirHRRuntime.Entry(__hr_m1))(__self);
        public static readonly global::System.Reflection.MethodBase __hr_m2 = global::Air.HotReload.AirHRRuntime.Method(typeof(global::Air.HotReload.TestTarget.Animal), "Speak");
        private static string __hr_call2(global::Air.HotReload.TestTarget.Animal __self) => ((delegate*<global::Air.HotReload.TestTarget.Animal, string> )global::Air.HotReload.AirHRRuntime.Base(typeof(global::Air.HotReload.TestTarget.Dog), __hr_m2))(__self);
    }
}