using System;
using System.Collections.Generic;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

/// <summary>
/// Exact function boundaries recovered from the DWARF call frame information (<c>.eh_frame_hdr</c> +
/// <c>.eh_frame</c>) of an ELF image.
/// </summary>
/// <remarks>
/// <para>
/// Android's NDK compiles everything with unwind tables (IL2CPP relies on C++ exceptions), so every function in
/// <c>libil2cpp.so</c> has an FDE, including one-instruction tail-call thunks. <c>.eh_frame_hdr</c> lives in a
/// PT_GNU_EH_FRAME segment that the loader maps read-only, so the table can be read straight from memory without
/// section headers or the file on disk.
/// </para>
/// </remarks>
internal sealed class EhFrameFunctionTable
{
    // DW_EH_PE_* pointer encodings
    private const byte DW_EH_PE_omit = 0xFF;
    private const byte DW_EH_PE_absptr = 0x00;
    private const byte DW_EH_PE_uleb128 = 0x01;
    private const byte DW_EH_PE_udata2 = 0x02;
    private const byte DW_EH_PE_udata4 = 0x03;
    private const byte DW_EH_PE_udata8 = 0x04;
    private const byte DW_EH_PE_sleb128 = 0x09;
    private const byte DW_EH_PE_sdata2 = 0x0A;
    private const byte DW_EH_PE_sdata4 = 0x0B;
    private const byte DW_EH_PE_sdata8 = 0x0C;
    private const byte DW_EH_PE_pcrel = 0x10;
    private const byte DW_EH_PE_datarel = 0x30;
    private const byte DW_EH_PE_indirect = 0x80;

    private readonly ElfImage _image;
    private readonly ulong _hdr;
    private readonly ulong _table;
    private readonly int _count;
    private readonly Dictionary<ulong, byte> _cieFdeEncodingCache = new();

    private EhFrameFunctionTable(ElfImage image, ulong hdr, ulong table, int count)
    {
        _image = image;
        _hdr = hdr;
        _table = table;
        _count = count;
    }

    /// <summary>Number of functions (FDEs) indexed by the table.</summary>
    public int Count => _count;

    /// <summary>Builds the table for the image, or returns null if the image has no usable <c>.eh_frame_hdr</c>.</summary>
    public static EhFrameFunctionTable? TryCreate(ElfImage image)
    {
        var hdr = image.EhFrameHdrAddress;
        if (hdr == 0)
            return null;

        var header = image.Read(hdr, 4);
        if (header.Length < 4 || header[0] != 1)
            return null;

        var ehFramePtrEnc = header[1];
        var fdeCountEnc = header[2];
        var tableEnc = header[3];

        // The binary search table is only usable in its canonical form: sorted pairs of datarel sdata4 values.
        if (tableEnc != (DW_EH_PE_datarel | DW_EH_PE_sdata4) || fdeCountEnc == DW_EH_PE_omit)
            return null;

        var cursor = hdr + 4;
        if (!TryReadEncoded(image, ref cursor, ehFramePtrEnc, hdr, out _) ||
            !TryReadEncoded(image, ref cursor, fdeCountEnc, hdr, out var count) || count == 0 || count > int.MaxValue / 8)
            return null;

        if (image.Read(cursor, (int)count * 8).Length != (int)count * 8)
            return null;

        return new EhFrameFunctionTable(image, hdr, cursor, (int)count);
    }

    private ulong EntryStart(int index)
    {
        _image.TryReadUInt32(_table + (ulong)index * 8, out var raw);
        return _hdr + (ulong)(long)(int)raw;
    }

    private ulong EntryFde(int index)
    {
        _image.TryReadUInt32(_table + (ulong)index * 8 + 4, out var raw);
        return _hdr + (ulong)(long)(int)raw;
    }

    /// <summary>Gets the start address of the <paramref name="index"/>-th function in address order.</summary>
    public ulong GetStart(int index) => EntryStart(index);

    /// <summary>
    /// Finds the function containing <paramref name="address"/>. Returns false if no FDE covers the address.
    /// </summary>
    public bool TryFindFunction(ulong address, out ulong start, out ulong size)
    {
        start = size = 0;
        int lo = 0, hi = _count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (int)((uint)(lo + hi) >> 1);
            if (EntryStart(mid) <= address)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (found < 0 || !TryReadFdeRange(EntryFde(found), out var pcBegin, out var pcRange))
            return false;

        if (address < pcBegin || address - pcBegin >= pcRange)
            return false;

        start = pcBegin;
        size = pcRange;
        return true;
    }

    private bool TryReadFdeRange(ulong fde, out ulong pcBegin, out ulong pcRange)
    {
        pcBegin = pcRange = 0;
        if (!_image.TryReadUInt32(fde, out var length) || length == 0 || length == 0xFFFFFFFF)
            return false;
        if (!_image.TryReadUInt32(fde + 4, out var ciePointer) || ciePointer == 0)
            return false;

        var cie = fde + 4 - ciePointer;
        if (!TryGetFdeEncoding(cie, out var encoding))
            return false;

        var cursor = fde + 8;
        if (!TryReadEncoded(_image, ref cursor, encoding, 0, out pcBegin))
            return false;
        // pc_range uses the value format of the encoding but is never relative
        return TryReadEncoded(_image, ref cursor, (byte)(encoding & 0x0F), 0, out pcRange);
    }

    private bool TryGetFdeEncoding(ulong cie, out byte encoding)
    {
        if (_cieFdeEncodingCache.TryGetValue(cie, out encoding))
            return true;

        encoding = DW_EH_PE_absptr;
        if (!_image.TryReadUInt32(cie, out var length) || length == 0 || length == 0xFFFFFFFF)
            return false;
        if (!_image.TryReadUInt32(cie + 4, out var id) || id != 0)
            return false;

        var cursor = cie + 8;
        var version = ReadByte(ref cursor);
        var augmentation = new List<char>();
        while (true)
        {
            var c = ReadByte(ref cursor);
            if (c == 0) break;
            augmentation.Add((char)c);
            if (augmentation.Count > 16) return false;
        }

        ReadUleb(ref cursor); // code alignment
        ReadSleb(ref cursor); // data alignment
        if (version == 1) ReadByte(ref cursor); // return address register
        else ReadUleb(ref cursor);

        if (augmentation.Count > 0 && augmentation[0] == 'z')
        {
            ReadUleb(ref cursor); // augmentation data length
            for (var i = 1; i < augmentation.Count; i++)
            {
                switch (augmentation[i])
                {
                    case 'R':
                        encoding = ReadByte(ref cursor);
                        break;
                    case 'L':
                        ReadByte(ref cursor);
                        break;
                    case 'P':
                        var personalityEncoding = ReadByte(ref cursor);
                        if (!TryReadEncoded(_image, ref cursor, (byte)(personalityEncoding & ~DW_EH_PE_indirect), 0, out _))
                            return false;
                        break;
                    case 'S':
                    case 'B':
                    case 'G':
                        break;
                    default:
                        return false;
                }
            }
        }

        _cieFdeEncodingCache[cie] = encoding;
        return true;
    }

    private byte ReadByte(ref ulong cursor)
    {
        var span = _image.Read(cursor, 1);
        cursor++;
        return span.Length == 1 ? span[0] : (byte)0;
    }

    private ulong ReadUleb(ref ulong cursor)
    {
        ulong result = 0;
        var shift = 0;
        byte b;
        do
        {
            b = ReadByte(ref cursor);
            if (shift < 64) result |= (ulong)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 70);

        return result;
    }

    private long ReadSleb(ref ulong cursor)
    {
        long result = 0;
        var shift = 0;
        byte b;
        do
        {
            b = ReadByte(ref cursor);
            if (shift < 64) result |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0 && shift < 70);

        if (shift < 64 && (b & 0x40) != 0)
            result |= -1L << shift;
        return result;
    }

    private static bool TryReadEncoded(ElfImage image, ref ulong cursor, byte encoding, ulong dataBase, out ulong value)
    {
        value = 0;
        if (encoding == DW_EH_PE_omit)
            return false;

        var position = cursor;
        long raw;
        switch (encoding & 0x0F)
        {
            case DW_EH_PE_absptr:
            case DW_EH_PE_udata8:
            case DW_EH_PE_sdata8:
                if (!image.TryReadUInt64(cursor, out var u64)) return false;
                raw = (long)u64;
                cursor += 8;
                break;
            case DW_EH_PE_udata4:
                if (!image.TryReadUInt32(cursor, out var u32)) return false;
                raw = u32;
                cursor += 4;
                break;
            case DW_EH_PE_sdata4:
                if (!image.TryReadUInt32(cursor, out var s32)) return false;
                raw = (int)s32;
                cursor += 4;
                break;
            case DW_EH_PE_udata2:
            case DW_EH_PE_sdata2:
                {
                    var span = image.Read(cursor, 2);
                    if (span.Length < 2) return false;
                    var u16 = (ushort)(span[0] | (span[1] << 8));
                    raw = (encoding & 0x0F) == DW_EH_PE_sdata2 ? (short)u16 : u16;
                    cursor += 2;
                    break;
                }
            case DW_EH_PE_uleb128:
            case DW_EH_PE_sleb128:
                {
                    ulong result = 0;
                    var shift = 0;
                    byte b;
                    do
                    {
                        var span = image.Read(cursor++, 1);
                        if (span.Length == 0) return false;
                        b = span[0];
                        if (shift < 64) result |= (ulong)(b & 0x7F) << shift;
                        shift += 7;
                    } while ((b & 0x80) != 0 && shift < 70);

                    if ((encoding & 0x0F) == DW_EH_PE_sleb128 && shift < 64 && (b & 0x40) != 0)
                        result |= ulong.MaxValue << shift;
                    raw = (long)result;
                    break;
                }
            default:
                return false;
        }

        switch (encoding & 0x70)
        {
            case 0:
                value = (ulong)raw;
                break;
            case DW_EH_PE_pcrel:
                value = position + (ulong)raw;
                break;
            case DW_EH_PE_datarel:
                value = dataBase + (ulong)raw;
                break;
            default:
                return false;
        }

        return true;
    }
}
