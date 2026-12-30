using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Il2CppInterop.Common;

/// <summary>
/// Locates the native IL2CPP runtime library that the <see cref="IL2CPP"/> imports bind to.
/// </summary>
public static class Il2CppNativeLibrary
{
    /// <summary>The library name used by the <see cref="IL2CPP"/> imports.</summary>
    public const string ImportName = "GameAssembly";

    // Tried in order when GameAssembly itself can't be found.
    private static readonly string[] s_CandidateNames =
    [
        "libil2cpp.so",
        "GameAssembly.dll", "GameAssembly.so", "GameAssembly.dylib",
        "UserAssembly.dll", "UserAssembly.so",
    ];

    private static readonly Lock s_Lock = new();
    private static nint s_Handle;
    private static string? s_ResolvedName;

    /// <summary>Handle of the IL2CPP runtime library. Throws <see cref="DllNotFoundException"/> if it can't be found.</summary>
    public static nint Handle
    {
        get
        {
            if (TryGetHandle(out var handle))
                return handle;
            throw new DllNotFoundException(
                $"Couldn't find the IL2CPP runtime library (tried {ImportName}, {string.Join(", ", s_CandidateNames)}); " +
                $"hosts can provide it with {nameof(Il2CppNativeLibrary)}.{nameof(SetHandle)}");
        }
    }

    /// <summary>The name the library was found under, or null if it hasn't been resolved yet.</summary>
    public static string? ResolvedName => s_ResolvedName;

    /// <summary>
    /// Provides the handle of the IL2CPP runtime library, for hosts that load it themselves or know it under a name
    /// this class doesn't try. Must be called before the first <see cref="IL2CPP"/> call.
    /// </summary>
    public static void SetHandle(nint handle)
    {
        ArgumentOutOfRangeException.ThrowIfZero(handle);
        lock (s_Lock)
        {
            s_Handle = handle;
            s_ResolvedName = "(set by host)";
        }
    }

    /// <summary>Gets the handle of the IL2CPP runtime library, loading it on first use.</summary>
    public static bool TryGetHandle(out nint handle)
    {
        lock (s_Lock)
        {
            if (s_Handle == 0)
            {
                // The plain path overload goes straight to the OS loader, so this can't re-enter the resolving event.
                foreach (var name in (ReadOnlySpan<string>)[ImportName, .. s_CandidateNames])
                {
                    if (NativeLibrary.TryLoad(name, out var loaded))
                    {
                        s_Handle = loaded;
                        s_ResolvedName = name;
                        break;
                    }
                }
            }

            handle = s_Handle;
            return handle != 0;
        }
    }

    /// <summary>Looks up an export of the IL2CPP runtime library.</summary>
    public static bool TryGetExport(string name, out nint address)
    {
        address = 0;
        return TryGetHandle(out var handle) && NativeLibrary.TryGetExport(handle, name, out address);
    }

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "The handler must be in place before the first IL2CPP import is bound, whoever calls it.")]
    internal static void RegisterResolver()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(Il2CppNativeLibrary).Assembly) ?? AssemblyLoadContext.Default;
        context.ResolvingUnmanagedDll += OnResolvingUnmanagedDll;
        if (context != AssemblyLoadContext.Default)
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += OnResolvingUnmanagedDll;
    }

    private static nint OnResolvingUnmanagedDll(Assembly assembly, string libraryName)
    {
        if (!string.Equals(libraryName, ImportName, StringComparison.OrdinalIgnoreCase))
            return 0;
        return TryGetHandle(out var handle) ? handle : 0;
    }
}
