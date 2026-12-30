using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

/// <summary>
/// Finds the image a loaded code address belongs to: via <c>dladdr</c> (Android, Linux, macOS), falling back to
/// <c>/proc/self/maps</c> on Linux and Android.
/// </summary>
internal static unsafe class UnixModuleInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public IntPtr dli_fname;
        public IntPtr dli_fbase;
        public IntPtr dli_sname;
        public IntPtr dli_saddr;
    }

    // dladdr lives in libdl on Android and older glibc, in libc on glibc 2.34+ and libSystem on macOS.
    private static readonly string[] s_Libraries = ["libdl.so", "libdl.so.2", "libc.so.6", "libc.so", "/usr/lib/libSystem.B.dylib"];

    private static readonly Lazy<IntPtr> s_Dladdr = new(() =>
    {
        if (OperatingSystem.IsWindows())
            return IntPtr.Zero;
        foreach (var library in s_Libraries)
        {
            if (NativeLibrary.TryLoad(library, out var handle) && NativeLibrary.TryGetExport(handle, "dladdr", out var dladdr))
                return dladdr;
        }

        return IntPtr.Zero;
    });

    /// <summary>
    /// Gets the address the image containing <paramref name="address"/> is mapped at (where its file header is), or
    /// returns false if neither <c>dladdr</c> nor <c>/proc/self/maps</c> can tell.
    /// </summary>
    public static bool TryGetImageBase(IntPtr address, out IntPtr imageBase) => TryGetImage(address, out imageBase, out _);

    /// <summary>
    /// Gets the base address and path of the image containing <paramref name="address"/>. On Android, libraries
    /// loaded straight from an APK are reported as <c>/data/app/.../base.apk!/lib/arm64-v8a/libfoo.so</c>.
    /// </summary>
    public static bool TryGetImage(IntPtr address, out IntPtr imageBase, out string? path)
    {
        imageBase = IntPtr.Zero;
        path = null;
        var dladdr = s_Dladdr.Value;
        DlInfo info;
        if (dladdr != IntPtr.Zero &&
            ((delegate* unmanaged<IntPtr, DlInfo*, int>)dladdr)(address, &info) != 0 && info.dli_fbase != IntPtr.Zero)
        {
            imageBase = info.dli_fbase;
            path = info.dli_fname == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(info.dli_fname);
            return true;
        }

        return TryGetImageFromProcMaps(address, out imageBase, out path);
    }

    /// <summary>
    /// Finds the image containing <paramref name="address"/> from <c>/proc/self/maps</c>: the nearest readable mapping
    /// of the same file at or below the address that starts with an ELF header.
    /// </summary>
    /// <remarks>
    /// A library usually spans several mappings (and .NET's <c>Process.Modules</c> can list it several times when
    /// something like <c>[anon:.bss]</c> or a padding reservation sits between them), so neither the first nor the last
    /// entry is reliably the start of the image. Searching down from the address for the ELF header also works for
    /// libraries mapped straight out of an APK, where the path is <c>base.apk</c> and file offset 0 is the zip, not the
    /// library.
    /// </remarks>
    public static bool TryGetImageFromProcMaps(IntPtr address, out IntPtr imageBase, out string? path)
    {
        imageBase = IntPtr.Zero;
        path = null;
        if (!File.Exists("/proc/self/maps"))
            return false;

        var mappings = new List<(ulong Start, ulong End, bool Readable, string Path)>();
        foreach (var line in File.ReadLines("/proc/self/maps"))
        {
            // start-end perms offset dev inode [path]
            var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6)
                continue;
            var range = parts[0].Split('-');
            if (range.Length != 2 ||
                !ulong.TryParse(range[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var start) ||
                !ulong.TryParse(range[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var end))
                continue;
            mappings.Add((start, end, parts[1].Length > 0 && parts[1][0] == 'r', parts[5].Trim()));
        }

        var target = (ulong)address;
        var containing = mappings.FindIndex(m => target >= m.Start && target < m.End);
        if (containing < 0 || mappings[containing].Path.Length == 0 || mappings[containing].Path[0] == '[')
            return false;

        var file = mappings[containing].Path;
        for (var i = containing; i >= 0; i--)
        {
            var mapping = mappings[i];
            if (mapping.Path != file || !mapping.Readable || mapping.End - mapping.Start < 4)
                continue;
            if (*(uint*)mapping.Start == 0x464C457F) // "\x7FELF"
            {
                imageBase = (IntPtr)(long)mapping.Start;
                path = file;
                return true;
            }
        }

        return false;
    }
}
