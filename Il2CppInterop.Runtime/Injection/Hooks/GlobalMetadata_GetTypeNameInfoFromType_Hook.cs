using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Iced.Intel;
using Il2CppInterop.Common;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Runtime;
using Microsoft.Extensions.Logging;
using TerraFX.Interop.Windows;
using NativeType = Il2CppInterop.Runtime.Injection.Hooks.Class_FromIl2CppType_Hook.Il2CppType;

namespace Il2CppInterop.Runtime.Injection.Hooks;

internal sealed unsafe class GlobalMetadata_GetTypeNameInfoFromType_Hook : Hook<GlobalMetadata_GetTypeNameInfoFromType_Hook.MethodDelegate>
{
    public override string TargetMethodName => "GlobalMetadata::GetTypeNameInfoFromType";
    public override MethodDelegate GetDetour() => GetTypeNameInfo;

    // Unity 6000.6 il2cpp-runtime-metadata.h. Windows x64 passes this result by address.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Il2CppTypeNameInfo
    {
        internal IntPtr Image;
        internal IntPtr Namespace;
        internal IntPtr Name;
        internal IntPtr DeclaringType;
        internal IntPtr GenericContainerHandle;
        internal byte IsGeneric;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate Il2CppTypeNameInfo* MethodDelegate(Il2CppTypeNameInfo* result, NativeType* type);

    // Unity 6000.6 can bypass Class::FromIl2CppType when formatting a name.
    // Only intercept tokens allocated by this runtime. Native metadata belongs to Unity.
    private Il2CppTypeNameInfo* GetTypeNameInfo(Il2CppTypeNameInfo* result, NativeType* type)
    {
        if (result == null || type == null || (nint)type->data >= 0 ||
            type->type is not (Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE) ||
            !InjectorHelpers.s_InjectedClasses.TryGetValue((nint)type->data, out var classPointer))
            return Original(result, type);

        var klass = UnityVersionHandler.Wrap((Il2CppClass*)classPointer);
        *result = default;
        result->Image = (IntPtr)klass.Image;
        result->Namespace = klass.Namespace;
        result->Name = klass.Name;
        if (klass.DeclaringType != null)
            result->DeclaringType = UnityVersionHandler.Wrap(klass.DeclaringType).ByValArg.Pointer;
        return result;
    }

    public override void TargetMethodNotFound() =>
        Logger.Instance.LogWarning("Could not verify {MethodName}. Type-name lookups on injected classes are unprotected.", TargetMethodName);

    public override IntPtr FindTargetMethod()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return IntPtr.Zero;

        return FindWindowsTarget();
    }

    [SupportedOSPlatform("windows6.1")]
    private static IntPtr FindWindowsTarget()
    {
        if (sizeof(Il2CppTypeNameInfo) != 48 ||
            !InjectorHelpers.TryGetIl2CppExport(nameof(IL2CPP.il2cpp_type_get_name), out var api))
            return IntPtr.Zero;

        const uint executableRead = PAGE.PAGE_EXECUTE_READ | PAGE.PAGE_EXECUTE_READWRITE | PAGE.PAGE_EXECUTE_WRITECOPY;
        var module = InjectorHelpers.Il2CppModule;
        var regions = MemoryUtils.GetModuleRegions(module)
            .Where(r => r.State == MEM.MEM_COMMIT && (r.Protect & PAGE.PAGE_GUARD) == 0 && (r.Protect & executableRead) != 0)
            .ToArray();
        bool CanReadCode(nint address, int length) =>
            (nuint)(address - module.BaseAddress) < (nuint)module.ModuleMemorySize &&
            (nuint)(address - module.BaseAddress) + (nuint)length <= (nuint)module.ModuleMemorySize &&
            regions.Any(r =>
                (nuint)length <= r.RegionSize && (nuint)(address - (nint)r.BaseAddress) <= r.RegionSize - (nuint)length);

        return FindHelper(api, CanReadCode);
    }

    private static nint FindHelper(nint api, Func<nint, int, bool> canReadCode)
    {
        // JumpTargets reads at most 1000 bytes. Keep each walk inside readable GameAssembly code.
        // Of the targets called by the selected formatter, require a single matching helper.
        const int walkLength = 1000;
        const int prologueLength = 96;
        if (!canReadCode(api, walkLength)) return IntPtr.Zero;
        try
        {
            var getName = XrefScannerLowLevel.JumpTargets(api).FirstOrDefault();
            if (!canReadCode(getName, walkLength)) return IntPtr.Zero;
            var formatter = XrefScannerLowLevel.JumpTargets(getName).SingleOrDefault();
            if (!canReadCode(formatter, walkLength)) return IntPtr.Zero;
            return XrefScannerLowLevel.JumpTargets(formatter).Distinct()
                .Where(target => canReadCode(target, prologueLength) && MatchesTypeNameInfo(target, prologueLength))
                .SingleOrDefault();
        }
        catch (InvalidOperationException) { return IntPtr.Zero; } // Ambiguous call chain or signature.
        catch (ArgumentOutOfRangeException) { return IntPtr.Zero; } // Unsupported branch encoding.
    }

    private static bool MatchesTypeNameInfo(nint target, int length)
    {
        using var bytes = new UnmanagedMemoryStream((byte*)target, length);
        var decoder = Decoder.Create(64, new StreamCodeReader(bytes));
        decoder.IP = (ulong)target;

        // Only allow stack setup before the type read. Don't match unrelated stores
        // if the compiler has already repurposed either argument register.
        for (int i = 0; i < 8; ++i)
        {
            decoder.Decode(out var op);
            if (op.HasSegmentPrefix) return false;
            if (op.Code == Code.Push_r64 ||
                (op.Code == Code.Mov_rm64_r64 && op.MemoryBase == Register.RSP && op.MemoryIndex == Register.None) ||
                (op.Code is Code.Sub_rm64_imm8 or Code.Sub_rm64_imm32 && op.Op0Register == Register.RSP))
                continue;

            if (op.Code != Code.Movsx_r32_rm8 || op.Op0Register != Register.EAX ||
                op.MemoryBase != Register.RDX || op.MemoryIndex != Register.None || op.MemoryDisplacement64 != 10)
                return false;

            decoder.Decode(out var clear);
            if (clear.Code != Code.Xorps_xmm_xmmm128 || clear.Op0Register != Register.XMM0 ||
                clear.Op1Register != Register.XMM0) return false;

            // The Windows x64 helper clears exactly 48 bytes, then dispatches on the type kind.
            // Account for interleaved argument saves and the switch index adjustment.
            int offset = 0;
            bool adjusted = false;
            for (int j = 0; j < 8; ++j)
            {
                decoder.Decode(out op);
                if (op.HasSegmentPrefix) return false;
                if (op.Code == Code.Mov_r64_rm64 && op.Op0Register is Register.RBX or Register.RDI or Register.RSI &&
                    op.Op1Register is Register.RCX or Register.RDX) continue;
                if (!adjusted && op.Code == Code.Dec_rm32 && op.Op0Register == Register.EAX)
                {
                    adjusted = true;
                    continue;
                }
                if (offset == sizeof(Il2CppTypeNameInfo))
                {
                    // The switch subtracts one from the type kind, then skips the table
                    // for unsigned indices above the last supported type.
                    const int lastIndex = (int)Il2CppTypeEnum.IL2CPP_TYPE_ENUM - 1;
                    if (!adjusted || op.Code != Code.Cmp_rm32_imm8 || op.Op0Register != Register.EAX ||
                        op.Immediate8 != lastIndex) return false;
                    decoder.Decode(out var branch);
                    return branch.Mnemonic == Mnemonic.Ja && branch.NearBranch64 > branch.NextIP;
                }
                if (op.Code != Code.Movups_xmmm128_xmm || op.Op1Register != Register.XMM0 ||
                    op.MemoryBase != Register.RCX || op.MemoryIndex != Register.None ||
                    op.MemoryDisplacement64 != (ulong)offset) return false;
                offset += 16;
            }
            return false;
        }
        return false;
    }
}
