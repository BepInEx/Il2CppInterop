using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Extensions;
using Il2CppInterop.Runtime.Startup;
using Il2CppInterop.Runtime.Structs;
using Il2CppInterop.Runtime.Structs.VersionSpecific.MethodInfo;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks;

internal unsafe class MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook :
    Hook<MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook.MethodDelegate>
{
    public override string TargetMethodName => "MetadataCache::GetTypeInfoFromTypeDefinitionIndex";
    public override MethodDelegate GetDetour() => Hook;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate Il2CppClass* MethodDelegate(int index);

    private Il2CppClass* Hook(int index)
    {
        if (TokenAllocator.TryGetClassPointer(index, out var classPtr))
            return (Il2CppClass*)classPtr;

        return Original(index);
    }

    [RequiresUnreferencedCode("")]
    [RequiresDynamicCode("")]
    private IntPtr FindGetTypeInfoFromTypeDefinitionIndex(bool forceICallMethod = false)
    {
        IntPtr getTypeInfoFromTypeDefinitionIndex = IntPtr.Zero;

        // il2cpp_image_get_class is added in 2018.3.0f1
        if (Il2CppInteropRuntime.Instance.UnityVersion.LessThan(2018, 3, 0) || forceICallMethod)
        {
            // (Kasuromi): RuntimeHelpers.InitializeArray calls an il2cpp icall, proxy function does some magic before it invokes it
            // https://github.com/Unity-Technologies/mono/blob/unity-2018.2/mcs/class/corlib/System.Runtime.CompilerServices/RuntimeHelpers.cs#L53-L54
            IntPtr runtimeHelpersInitializeArray = INativeMethodInfoStruct.FromGeneratedMethod(
                typeof(Il2CppSystem.Runtime.CompilerServices.RuntimeHelpers)
                    .GetMethod(nameof(Il2CppSystem.Runtime.CompilerServices.RuntimeHelpers.InitializeArray), new Type[] { typeof(Il2CppSystem.Array), typeof(IntPtr) })
            )!.MethodPointer;
            Logger.Instance.LogTrace("Il2CppSystem.Runtime.CompilerServices.RuntimeHelpers::InitializeArray: 0x{RuntimeHelpersInitializeArrayAddress}", runtimeHelpersInitializeArray.ToInt64().ToString("X2"));

            var runtimeHelpersInitializeArrayICall = XrefScanner.JumpTargets(runtimeHelpersInitializeArray).Last();
            if (XrefScanner.JumpTargets(runtimeHelpersInitializeArrayICall).Count() == 1)
            {
                // is a thunk function
                Logger.Instance.LogTrace("RuntimeHelpers::thunk_InitializeArray: 0x{RuntimeHelpersInitializeArrayICallAddress}", runtimeHelpersInitializeArrayICall.ToInt64().ToString("X2"));
                runtimeHelpersInitializeArrayICall = XrefScanner.JumpTargets(runtimeHelpersInitializeArrayICall).Single();
            }

            Logger.Instance.LogTrace("RuntimeHelpers::InitializeArray: 0x{RuntimeHelpersInitializeArrayICallAddress}", runtimeHelpersInitializeArrayICall.ToInt64().ToString("X2"));

            var typeGetUnderlyingType = XrefScanner.JumpTargets(runtimeHelpersInitializeArrayICall).ElementAt(1);
            Logger.Instance.LogTrace("Type::GetUnderlyingType: 0x{TypeGetUnderlyingTypeAddress}", typeGetUnderlyingType.ToInt64().ToString("X2"));

            getTypeInfoFromTypeDefinitionIndex = XrefScanner.JumpTargets(typeGetUnderlyingType).First();
        }
        else
        {
            var imageGetClassAPI = Il2CppModule.GetExport(nameof(IL2CPP.il2cpp_image_get_class));
            Logger.Instance.LogTrace("il2cpp_image_get_class: 0x{ImageGetClassApiAddress}", imageGetClassAPI.ToInt64().ToString("X2"));

            var imageGetType = XrefScanner.JumpTargets(imageGetClassAPI).First();
            Logger.Instance.LogTrace("Image::GetType: 0x{ImageGetTypeAddress}", imageGetType.ToInt64().ToString("X2"));

            var imageGetTypeXrefs = XrefScanner.JumpTargets(imageGetType).ToArray();

            if (imageGetTypeXrefs.Length == 0)
            {
                // (Kasuromi): Image::GetType appears to be inlined in il2cpp_image_get_class on some occasions,
                // if the unconditional xrefs are 0 then we are in the correct method (seen on unity 2019.3.15)
                getTypeInfoFromTypeDefinitionIndex = imageGetType;
            }
            else getTypeInfoFromTypeDefinitionIndex = imageGetTypeXrefs[0];

            if ((getTypeInfoFromTypeDefinitionIndex.ToInt64() & 0xF) != 0)
            {
                Logger.Instance.LogTrace("Image::GetType xref wasn't aligned, attempting to resolve from icall");
                return FindGetTypeInfoFromTypeDefinitionIndex(true);
            }

            if (imageGetTypeXrefs.Count() > 1 && UnityVersionHandler.IsMetadataV29OrHigher)
            {
                // (Kasuromi): metadata v29 introduces handles and adds extra calls, a check for unity versions might be necessary in the future

                Logger.Instance.LogTrace($"imageGetTypeXrefs.Length: {imageGetTypeXrefs.Length}");

                // If the game is built as IL2CPP Master, GetAssemblyTypeHandle is inlined, xrefs length is 3 and it's the first function call,
                // if not, it's the last call.
                var getTypeInfoFromHandle = imageGetTypeXrefs.Length == 2 ? imageGetTypeXrefs.Last() : imageGetTypeXrefs.First();

                Logger.Instance.LogTrace($"getTypeInfoFromHandle: {getTypeInfoFromHandle:X2}");

                var getTypeInfoFromHandleXrefs = XrefScanner.JumpTargets(getTypeInfoFromHandle).ToArray();

                // If getTypeInfoFromHandle xrefs is not a single call, it's the function we want, if not, we keep xrefing until we find it
                if (getTypeInfoFromHandleXrefs.Length != 1)
                {
                    getTypeInfoFromTypeDefinitionIndex = getTypeInfoFromHandle;
                    Logger.Instance.LogTrace($"Xrefs length was not 1, getTypeInfoFromTypeDefinitionIndex: {getTypeInfoFromTypeDefinitionIndex:X2}");
                }
                else
                {
                    // Two calls, second one (GetIndexForTypeDefinitionInternal) is inlined
                    getTypeInfoFromTypeDefinitionIndex = getTypeInfoFromHandleXrefs.Single();

                    // Xref scanner is sometimes confused about getTypeInfoFromHandle so we walk all the thunks until we hit the big method we need
                    while (XrefScanner.JumpTargets(getTypeInfoFromTypeDefinitionIndex).ToArray().Length == 1)
                    {
                        var newTarget = XrefScanner.JumpTargets(getTypeInfoFromTypeDefinitionIndex).Single();
                        if (newTarget == getTypeInfoFromTypeDefinitionIndex)
                            break;
                        getTypeInfoFromTypeDefinitionIndex = newTarget;
                    }

                    // On ELF builds (GCC), GetTypeInfoFromHandle stays a function of its own: it turns the handle
                    // into an index and tail-jumps to GetTypeInfoFromTypeDefinitionIndex, once from each of its two
                    // division paths (64-bit and 32-bit). Image::GetType then has that single callee, so it is what
                    // was picked, and the detour got a handle where it expects an index. Follow such a relay, a
                    // function whose jumps all go to one target, to that target. MSVC builds emit a single jump
                    // and are left as they were.
                    while (getTypeInfoFromTypeDefinitionIndex != IntPtr.Zero)
                    {
                        var targets = XrefScanner.JumpTargets(getTypeInfoFromTypeDefinitionIndex).ToArray();
                        if (targets.Length < 2 || targets.Distinct().Count() != 1) break;
                        var newTarget = targets.FirstOrDefault(x => x != IntPtr.Zero && x != getTypeInfoFromTypeDefinitionIndex);
                        if (newTarget == IntPtr.Zero)
                            break;
                        Logger.Instance.LogTrace("0x{From} only relays to 0x{To}, following it",
                            getTypeInfoFromTypeDefinitionIndex.ToInt64().ToString("X2"), newTarget.ToInt64().ToString("X2"));
                        getTypeInfoFromTypeDefinitionIndex = newTarget;
                    }
                }
            }
        }

        return getTypeInfoFromTypeDefinitionIndex;
    }

    [RequiresUnreferencedCode("")]
    [RequiresDynamicCode("")]
    public override IntPtr FindTargetMethod()
    {
        if (Il2CppModule.IsArm64)
            return (IntPtr)(long)Il2CppModule.Arm64Locator.FindGetTypeInfoFromTypeDefinitionIndex();

        return FindTargetMethodX86();
    }

    [RequiresUnreferencedCode("")]
    [RequiresDynamicCode("")]
    private IntPtr FindTargetMethodX86()
    {
        return FindGetTypeInfoFromTypeDefinitionIndex();
    }
}
