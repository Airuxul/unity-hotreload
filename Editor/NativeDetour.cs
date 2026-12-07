using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 在原方法机器码入口写跳转。入口被分发函数占着、又要执行原代码时，把被覆盖的那几条指令
    /// 搬到 trampoline 里执行，再跳回原方法后面。目前只支持 Windows x64（Mono JIT）。
    /// </summary>
    static unsafe class NativeDetour
    {
        public const int JumpSize = 12; // mov rax, imm64 ; jmp rax

        /// <summary>入口处保存的原始字节数：够 trampoline 搬完被覆盖到的整条指令。</summary>
        public const int SavedSize = 32;

        // Unity Mono 的 _MonoMethod 结构（class-internals.h）：flags/iflags/token/klass/signature/name 之后是位域，
        // skip_visibility 是第 13 位。补丁要访问原类型的 private 成员，必须在 JIT 之前置位，否则抛 FieldAccessException
        const int MonoMethodBitfieldOffset64 = 8 + 8 * 3;
        const ushort SkipVisibilityBit = 1 << 13;

        const int TrampolineSize = SavedSize + JumpSize;
        const int PageSize = 4096;

        static readonly List<IntPtr> s_Pages = new List<IntPtr>();
        static int s_PageUsed = PageSize;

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
            var bytes = new byte[SavedSize];
            Marshal.Copy(address, bytes, 0, SavedSize);
            return bytes;
        }

        public static void WriteJump(IntPtr from, IntPtr to)
        {
            Write(from, Jump(to));
        }

        /// <summary>写回入口处被跳转覆盖的原始字节。</summary>
        public static void Restore(IntPtr address, byte[] original)
        {
            var code = new byte[JumpSize];
            Array.Copy(original, code, JumpSize);
            Write(address, code);
        }

        static void Write(IntPtr address, byte[] code)
        {
            if (!VirtualProtect(address, (UIntPtr)code.Length, PAGE_EXECUTE_READWRITE, out var old))
            {
                throw new InvalidOperationException("VirtualProtect 失败，错误码 " + Marshal.GetLastWin32Error());
            }
            Marshal.Copy(code, 0, address, code.Length);
            VirtualProtect(address, (UIntPtr)code.Length, old, out _);
            FlushInstructionCache(GetCurrentProcess(), address, (UIntPtr)code.Length);
        }

        static byte[] Jump(IntPtr to)
        {
            var code = new byte[JumpSize];
            code[0] = 0x48;
            code[1] = 0xB8;
            BitConverter.GetBytes(to.ToInt64()).CopyTo(code, 2);
            code[10] = 0xFF;
            code[11] = 0xE0;
            return code;
        }

        /// <summary>原代码的 trampoline：执行入口处被跳转覆盖的指令，再跳回原方法后续代码。</summary>
        public static IntPtr Trampoline(IntPtr address, byte[] original)
        {
            var length = PrologueLength(original);
            if (length < 0) throw new NotSupportedException("方法开头有暂不支持搬移的指令：" + BitConverter.ToString(original, 0, JumpSize));

            var code = new byte[length + JumpSize];
            Array.Copy(original, code, length);
            Jump(address + length).CopyTo(code, length);

            var trampoline = Allocate();
            Marshal.Copy(code, 0, trampoline, code.Length);
            FlushInstructionCache(GetCurrentProcess(), trampoline, (UIntPtr)code.Length);
            return trampoline;
        }

        public static void FreeTrampolines()
        {
            foreach (var page in s_Pages) VirtualFree(page, UIntPtr.Zero, MEM_RELEASE);
            s_Pages.Clear();
            s_PageUsed = PageSize;
        }

        static IntPtr Allocate()
        {
            if (s_PageUsed + TrampolineSize > PageSize)
            {
                var page = VirtualAlloc(IntPtr.Zero, (UIntPtr)PageSize, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (page == IntPtr.Zero) throw new InvalidOperationException("VirtualAlloc 失败，错误码 " + Marshal.GetLastWin32Error());
                s_Pages.Add(page);
                s_PageUsed = 0;
            }
            var result = s_Pages[s_Pages.Count - 1] + s_PageUsed;
            s_PageUsed += TrampolineSize;
            return result;
        }

        // ───────────── 指令长度 ─────────────

        /// <summary>覆盖 JumpSize 字节需要搬走的整条指令总长；遇到不认识或与位置相关的指令返回 -1。</summary>
        static int PrologueLength(byte[] code)
        {
            var offset = 0;
            while (offset < JumpSize)
            {
                var length = InstructionLength(code, offset);
                if (length <= 0 || offset + length > code.Length) return -1;
                offset += length;
            }
            return offset;
        }

        // 只认 Mono JIT 方法开头会出现的指令：push / pop、mov / sub / xor 这类 ModRM 运算、立即数装载、SSE 寄存器保存。
        // RIP 相对寻址和跳转搬走后地址会错，一律拒绝
        static int InstructionLength(byte[] c, int start)
        {
            var i = start;
            var operand16 = false;
            while (c[i] == 0x66 || c[i] == 0xF2 || c[i] == 0xF3)
            {
                operand16 |= c[i] == 0x66;
                i++;
            }
            var rexW = false;
            if ((c[i] & 0xF0) == 0x40)
            {
                rexW = (c[i] & 0x08) != 0;
                i++;
            }

            var op = c[i++];
            if (op >= 0x50 && op <= 0x5F) return i - start;
            if (op >= 0xB8 && op <= 0xBF) return i - start + (rexW ? 8 : operand16 ? 2 : 4);
            switch (op)
            {
                case 0x01: case 0x03: case 0x29: case 0x2B: case 0x31: case 0x33: case 0x39: case 0x3B:
                case 0x85: case 0x88: case 0x89: case 0x8A: case 0x8B: case 0x8D:
                    return ModRm(c, i, 0, start);
                case 0x83: case 0xC6:
                    return ModRm(c, i, 1, start);
                case 0x81: case 0xC7:
                    return ModRm(c, i, operand16 ? 2 : 4, start);
                case 0x0F:
                    var op2 = c[i++];
                    return op2 is 0x10 or 0x11 or 0x28 or 0x29 or 0x57 or 0x5A or 0x7E or 0xD6 ? ModRm(c, i, 0, start) : -1;
                default:
                    return -1;
            }
        }

        static int ModRm(byte[] c, int i, int immediate, int start)
        {
            var modrm = c[i++];
            var mod = modrm >> 6;
            var rm = modrm & 7;
            if (mod != 3)
            {
                if (rm == 4)
                {
                    var sib = c[i++];
                    if (mod == 0 && (sib & 7) == 5) i += 4;
                }
                else if (mod == 0 && rm == 5)
                {
                    return -1;
                }
                if (mod == 1) i += 1;
                else if (mod == 2) i += 4;
            }
            return i + immediate - start;
        }

        const uint PAGE_EXECUTE_READWRITE = 0x40;
        const uint MEM_COMMIT = 0x1000;
        const uint MEM_RESERVE = 0x2000;
        const uint MEM_RELEASE = 0x8000;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32.dll")]
        static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);

        [DllImport("kernel32.dll")]
        static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
    }
}
