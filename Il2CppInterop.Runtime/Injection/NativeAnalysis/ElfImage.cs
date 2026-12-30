using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

/// <summary>
/// A read-only view of an ELF64 shared object, either as mapped by the dynamic loader in the current process
/// (<see cref="FromLoadedModule"/>) or as raw file bytes (for offline analysis and testing). All addresses taken
/// and returned are absolute addresses in the view's address space (load bias + ELF virtual address), so analysis
/// code doesn't need to care which kind of view it is working on.
/// </summary>
internal sealed unsafe class ElfImage : IDisposable
{
    private const uint PT_LOAD = 1;
    private const uint PT_GNU_EH_FRAME = 0x6474E550;
    private const uint PF_X = 1;

    private readonly Segment[] _segments;
    private GCHandle _pin;

    private readonly struct Segment(ulong start, ulong size, bool executable, byte* data)
    {
        public readonly ulong Start = start;
        public readonly ulong Size = size;
        public readonly bool Executable = executable;
        public readonly byte* Data = data;
    }

    private ElfImage(ulong loadBias, ushort machine, Segment[] segments, ulong ehFrameHdr, ulong ehFrameHdrSize, GCHandle pin)
    {
        LoadBias = loadBias;
        Machine = machine;
        _segments = segments;
        EhFrameHdrAddress = ehFrameHdr;
        EhFrameHdrSize = ehFrameHdrSize;
        _pin = pin;
    }

    /// <summary>Difference between runtime addresses and ELF virtual addresses.</summary>
    public ulong LoadBias { get; }

    /// <summary>e_machine (0xB7 = AArch64, 0x3E = x86-64).</summary>
    public ushort Machine { get; }

    /// <summary>Absolute address of the <c>.eh_frame_hdr</c> section (PT_GNU_EH_FRAME), or 0 if there is none.</summary>
    public ulong EhFrameHdrAddress { get; }

    public ulong EhFrameHdrSize { get; }

    /// <summary>
    /// Creates a view of a module mapped in the current process. <paramref name="headerAddress"/> must be the address
    /// at which the ELF header is mapped (e.g. <c>dladdr</c>'s <c>dli_fbase</c>). Only file-backed parts of PT_LOAD
    /// segments are exposed, so reads can't touch unmapped memory.
    /// </summary>
    public static ElfImage FromLoadedModule(IntPtr headerAddress)
    {
        var header = (byte*)headerAddress;
        ValidateHeader(new ReadOnlySpan<byte>(header, 64));

        var phoff = *(ulong*)(header + 0x20);
        var phentsize = *(ushort*)(header + 0x36);
        var phnum = *(ushort*)(header + 0x38);

        // The header is mapped at the page-aligned vaddr of the first PT_LOAD (which has file offset 0).
        ulong? firstLoadVaddr = null;
        for (var i = 0; i < phnum; i++)
        {
            var ph = header + phoff + (ulong)(i * phentsize);
            if (*(uint*)ph != PT_LOAD) continue;
            var vaddr = *(ulong*)(ph + 0x10);
            var align = *(ulong*)(ph + 0x30);
            firstLoadVaddr = align > 1 ? vaddr & ~(align - 1) : vaddr;
            break;
        }

        if (firstLoadVaddr == null)
            throw new BadImageFormatException("ELF image has no PT_LOAD segment");

        var bias = (ulong)headerAddress - firstLoadVaddr.Value;
        return Build(header, bias, (vaddr, _) => (IntPtr)(bias + vaddr), default);
    }

    /// <summary>Creates a view over the raw bytes of an ELF file, using a load bias of zero.</summary>
    public static ElfImage FromFileBytes(byte[] file)
    {
        ValidateHeader(file);
        var pin = GCHandle.Alloc(file, GCHandleType.Pinned);
        var basePtr = (byte*)pin.AddrOfPinnedObject();
        return Build(basePtr, 0, (_, offset) => (IntPtr)(basePtr + offset), pin);
    }

    private static void ValidateHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 64 || header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F')
            throw new BadImageFormatException("Not an ELF image");
        if (header[4] != 2)
            throw new BadImageFormatException("Only ELF64 images are supported");
        if (header[5] != 1)
            throw new BadImageFormatException("Only little-endian ELF images are supported");
    }

    private static ElfImage Build(byte* header, ulong bias, Func<ulong, ulong, IntPtr> locate, GCHandle pin)
    {
        var machine = *(ushort*)(header + 0x12);
        var phoff = *(ulong*)(header + 0x20);
        var phentsize = *(ushort*)(header + 0x36);
        var phnum = *(ushort*)(header + 0x38);

        var segments = new List<Segment>();
        ulong ehFrameHdr = 0, ehFrameHdrSize = 0;
        for (var i = 0; i < phnum; i++)
        {
            var ph = header + phoff + (ulong)(i * phentsize);
            var type = *(uint*)ph;
            var flags = *(uint*)(ph + 4);
            var offset = *(ulong*)(ph + 0x08);
            var vaddr = *(ulong*)(ph + 0x10);
            var filesz = *(ulong*)(ph + 0x20);

            if (type == PT_LOAD && filesz > 0)
                segments.Add(new Segment(bias + vaddr, filesz, (flags & PF_X) != 0, (byte*)locate(vaddr, offset)));
            else if (type == PT_GNU_EH_FRAME)
            {
                ehFrameHdr = bias + vaddr;
                ehFrameHdrSize = filesz;
            }
        }

        segments.Sort((a, b) => a.Start.CompareTo(b.Start));
        return new ElfImage(bias, machine, segments.ToArray(), ehFrameHdr, ehFrameHdrSize, pin);
    }

    private bool TryFindSegment(ulong address, out Segment segment)
    {
        foreach (var s in _segments)
        {
            if (address >= s.Start && address - s.Start < s.Size)
            {
                segment = s;
                return true;
            }
        }

        segment = default;
        return false;
    }

    public bool IsExecutable(ulong address) => TryFindSegment(address, out var s) && s.Executable;

    /// <summary>
    /// Returns up to <paramref name="length"/> bytes starting at <paramref name="address"/>, clamped to the end of the
    /// containing segment. Returns an empty span if the address isn't mapped by this image.
    /// </summary>
    public ReadOnlySpan<byte> Read(ulong address, int length)
    {
        if (!TryFindSegment(address, out var s))
            return ReadOnlySpan<byte>.Empty;
        var offset = address - s.Start;
        var available = s.Size - offset;
        var count = (int)Math.Min((ulong)length, available);
        return new ReadOnlySpan<byte>(s.Data + offset, count);
    }

    public void Dispose()
    {
        if (_pin.IsAllocated)
            _pin.Free();
    }

    public bool TryReadUInt32(ulong address, out uint value)
    {
        var span = Read(address, 4);
        if (span.Length < 4)
        {
            value = 0;
            return false;
        }

        value = MemoryMarshal.Read<uint>(span);
        return true;
    }

    public bool TryReadUInt64(ulong address, out ulong value)
    {
        var span = Read(address, 8);
        if (span.Length < 8)
        {
            value = 0;
            return false;
        }

        value = MemoryMarshal.Read<ulong>(span);
        return true;
    }
}
