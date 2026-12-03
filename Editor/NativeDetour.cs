using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 在原方法机器码入口写跳转。热更不需要再调用原实现，所以直接覆盖入口，不做 trampoline。
    /// 目前只支持 Windows x64（Mono JIT）。
    /// </summary>
    static unsafe class NativeDetour
    {
        public const int JumpSize = 12; // mov rax, imm64 ; jmp rax

        // Unity Mono 的 _MonoMethod 结构（class-internals.h）：flags/iflags/token/klass/signature/name 之后是位域，
        // skip_visibility 是第 13 位。补丁要访问原类型的 private 成员，必须在 JIT 之前置位，否则抛 FieldAccessException
        const int MonoMethodBitfieldOffset64 = 8 + 8 * 3;
        const ushort SkipVisibilityBit = 1 << 13;

        public static bool IsSupported => IntPtr.Size == 8
                                          && RuntimeInformation.ProcessArchitecture == Architecture.X64
                                          && RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static void SkipVisibility(MethodBase method)
        {
            var ptr = (byte*)method.MethodHandle.Value;
            if (ptr == null) return;
            var flags = (ushort*)(ptr + MonoMethodBitfieldOffset64);
            *flags |= SkipVisibilityBit;
        }

        public static IntPtr Prepare(MethodBase method)
        {
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            return method.MethodHandle.GetFunctionPointer();
        }

        public static byte[] Read(IntPtr address)
        {
            var bytes = new byte[JumpSize];
            Marshal.Copy(address, bytes, 0, JumpSize);
            return bytes;
        }

        public static void WriteJump(IntPtr from, IntPtr to)
        {
            var code = new byte[JumpSize];
            code[0] = 0x48;
            code[1] = 0xB8;
            BitConverter.GetBytes(to.ToInt64()).CopyTo(code, 2);
            code[10] = 0xFF;
            code[11] = 0xE0;
            Write(from, code);
        }

        public static void Write(IntPtr address, byte[] code)
        {
            if (!VirtualProtect(address, (UIntPtr)code.Length, PAGE_EXECUTE_READWRITE, out var old))
            {
                throw new InvalidOperationException("VirtualProtect 失败，错误码 " + Marshal.GetLastWin32Error());
            }
            Marshal.Copy(code, 0, address, code.Length);
            VirtualProtect(address, (UIntPtr)code.Length, old, out _);
            FlushInstructionCache(GetCurrentProcess(), address, (UIntPtr)code.Length);
        }

        const uint PAGE_EXECUTE_READWRITE = 0x40;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

        [DllImport("kernel32.dll")]
        static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
    }
}
