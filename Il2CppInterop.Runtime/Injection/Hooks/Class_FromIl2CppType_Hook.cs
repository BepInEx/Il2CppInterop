using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Structs;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks;

internal unsafe class Class_FromIl2CppType_Hook : Hook<Class_FromIl2CppType_Hook.MethodDelegate>
{
    public override string TargetMethodName => "Class::FromIl2CppType";
    public override MethodDelegate GetDetour() => Hook;

    /// Common version of the Il2CppType, the only thing that changed between unity version are the bitfields values that we don't use
    internal readonly struct Il2CppType
    {
        public readonly void* data;
        public readonly ushort attrs;
        public readonly Il2CppTypeEnum type;
        private readonly byte _bitfield;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate Il2CppClass* MethodDelegate(Il2CppType* type, bool throwOnError);

    private Il2CppClass* Hook(Il2CppType* type, bool throwOnError)
    {
        if (type == null)
            return Original(type, throwOnError);

        if ((nint)type->data < 0 && (type->type is Il2CppTypeEnum.IL2CPP_TYPE_CLASS or Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE))
        {
            TokenAllocator.TryGetClassPointer((nint)type->data, out var classPointer);
            return (Il2CppClass*)classPointer;
        }

        return Original(type, throwOnError);
    }

    [RequiresUnreferencedCode("")]
    [RequiresDynamicCode("")]
    public override IntPtr FindTargetMethod()
    {
        if (Il2CppModule.IsArm64)
            return (IntPtr)(long)Il2CppModule.Arm64Locator.FindClassFromIl2CppType();

        return FindTargetMethodX86();
    }

    [RequiresUnreferencedCode("")]
    [RequiresDynamicCode("")]
    private IntPtr FindTargetMethodX86()
    {
        var classFromTypeAPI = Il2CppModule.GetExport(nameof(IL2CPP.il2cpp_class_from_il2cpp_type));
        Logger.Instance.LogTrace("il2cpp_class_from_il2cpp_type: 0x{ClassFromTypeApiAddress}", classFromTypeAPI.ToInt64().ToString("X2"));

        return XrefScanner.JumpTargets(classFromTypeAPI).Single();
    }
}
