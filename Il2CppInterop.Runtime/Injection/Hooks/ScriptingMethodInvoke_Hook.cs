using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Injection.NativeAnalysis;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection.Hooks;

/// <summary>
/// Android only: guards Unity's <c>scripting_method_invoke</c> (in libunity.so) against a null method which can occur after replacing libunity.so with an unstripped variant.
/// Unity will abort execution in many cases without this hook.
/// </summary>
/// <remarks>
/// <para>
/// Based on <see href="https://github.com/All-Of-Us-Mods/FusionCore/blob/main/fusionApp/src/main/jni/fusion/src/hooking/libunity.cpp">the work of xtracube and co.</see>
/// </para>
/// </remarks>
internal unsafe class ScriptingMethodInvoke_Hook : Hook<ScriptingMethodInvoke_Hook.MethodDelegate>
{
    private const string LibraryName = "libunity.so";
    private const string AnchorSymbol = "JNI_OnLoad";

    // ScriptingObjectPtr scripting_method_invoke(ScriptingMethodPtr, ScriptingObjectPtr, ScriptingArguments&, ScriptingExceptionPtr*, bool)
    private const string TargetSymbol =
        "_Z23scripting_method_invoke18ScriptingMethodPtr18ScriptingObjectPtrR18ScriptingArgumentsP21ScriptingExceptionPtrb";

    private bool _loggedNullMethod;

    public override string TargetMethodName => "scripting_method_invoke";
    public override MethodDelegate GetDetour() => Hook;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void* MethodDelegate(void* method, void* obj, void* arguments, void* exception, [MarshalAs(UnmanagedType.U1)] bool convertArguments);

    private void* Hook(void* method, void* obj, void* arguments, void* exception, bool convertArguments)
    {
        if (method == null)
        {
            if (!_loggedNullMethod)
            {
                _loggedNullMethod = true;
                Logger.Instance.LogWarning("scripting_method_invoke was called with a null method (stripped?); returning null");
            }

            return null;
        }

        return Original(method, obj, arguments, exception, convertArguments);
    }

    public override void TargetMethodNotFound()
    {
        Logger.Instance.LogWarning(
            "scripting_method_invoke wasn't found (libunity.so without symbols?); calls to stripped methods may crash");
    }

    [RequiresUnreferencedCode("")]
    [RequiresDynamicCode("")]
    public override IntPtr FindTargetMethod()
    {
        try
        {
            return FindTargetMethodCore();
        }
        catch (Exception e)
        {
            Logger.Instance.LogWarning("Couldn't locate scripting_method_invoke: {Error}", e.Message);
            return IntPtr.Zero;
        }
    }

    private static IntPtr FindTargetMethodCore()
    {
        if (!NativeLibrary.TryLoad(LibraryName, out var handle) || !NativeLibrary.TryGetExport(handle, AnchorSymbol, out var anchor))
        {
            Logger.Instance.LogTrace("{Library} or its {Anchor} export isn't available", LibraryName, AnchorSymbol);
            return IntPtr.Zero;
        }

        // dladdr, or /proc/self/maps if that isn't usable
        if (!UnixModuleInfo.TryGetImage(anchor, out var imageBase, out var path) || string.IsNullOrEmpty(path))
            return IntPtr.Zero;

        var loadBias = ElfImage.FromLoadedModule(imageBase).LoadBias;
        Logger.Instance.LogTrace("{Library}: {Path}, base 0x{Base}, load bias 0x{Bias}", LibraryName, path,
            imageBase.ToInt64().ToString("X"), loadBias.ToString("X"));

        var symbols = ElfFileSymbols.Find(path!, AnchorSymbol, TargetSymbol);

        if (!symbols.TryGetValue(AnchorSymbol, out var fileAnchor) || loadBias + fileAnchor.Value != (ulong)anchor)
        {
            Logger.Instance.LogWarning("{Path} doesn't match the loaded {Library}; not hooking scripting_method_invoke", path, LibraryName);
            return IntPtr.Zero;
        }

        if (!symbols.TryGetValue(TargetSymbol, out var target))
            return IntPtr.Zero;

        if (target.Size != 0 && target.Size < (ulong)Arm64Il2CppLocator.MinimumHookableSize)
        {
            Logger.Instance.LogWarning("scripting_method_invoke is only {Size} bytes long; not hooking it", target.Size);
            return IntPtr.Zero;
        }

        return (IntPtr)(long)(loadBias + target.Value);
    }
}
