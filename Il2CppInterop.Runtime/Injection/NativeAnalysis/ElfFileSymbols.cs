using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

/// <summary>
/// Looks up symbols in an ELF64 file on disk, including <c>.symtab</c>, which (unlike <c>.dynsym</c>) isn't
/// mapped into memory and can only be read from the file. Supports Android's <c>base.apk!/lib/abi/libfoo.so</c>
/// paths for libraries loaded directly from an APK.
/// </summary>
internal static class ElfFileSymbols
{
    private const uint SHT_SYMTAB = 2;
    private const uint SHT_DYNSYM = 11;

    /// <summary>
    /// Finds the values (file virtual addresses) of the requested symbols. Symbols that aren't defined are missing
    /// from the result.
    /// </summary>
    public static Dictionary<string, (ulong Value, ulong Size)> Find(string path, params string[] names)
    {
        using var stream = Open(path);
        return Find(stream, names);
    }

    private static Stream Open(string path)
    {
        var separator = path.IndexOf("!/", StringComparison.Ordinal);
        if (separator < 0)
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        // Library inside an APK. Android requires such entries to be stored uncompressed, but the zip reader handles
        // either; copy it out so we can seek.
        var archivePath = path[..separator];
        var entryName = path[(separator + 2)..];
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.GetEntry(entryName) ?? throw new FileNotFoundException($"{entryName} not found in {archivePath}");
        var buffer = new MemoryStream((int)entry.Length);
        using (var entryStream = entry.Open())
            entryStream.CopyTo(buffer);
        buffer.Position = 0;
        return buffer;
    }

    private static Dictionary<string, (ulong Value, ulong Size)> Find(Stream stream, string[] names)
    {
        var wanted = new List<(string Name, byte[] Bytes)>();
        foreach (var name in names) wanted.Add((name, Encoding.UTF8.GetBytes(name)));
        var result = new Dictionary<string, (ulong, ulong)>();

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var ident = reader.ReadBytes(16);
        if (ident.Length < 16 || ident[0] != 0x7F || ident[1] != 'E' || ident[2] != 'L' || ident[3] != 'F' || ident[4] != 2 || ident[5] != 1)
            throw new BadImageFormatException("Not a little-endian ELF64 file");

        stream.Position = 0x28;
        var shoff = reader.ReadUInt64();
        stream.Position = 0x3A;
        var shentsize = reader.ReadUInt16();
        var shnum = reader.ReadUInt16();

        var sections = new (uint Type, ulong Offset, ulong Size, uint Link, ulong EntSize)[shnum];
        for (var i = 0; i < shnum; i++)
        {
            stream.Position = (long)shoff + (long)i * shentsize;
            reader.ReadUInt32(); // sh_name
            var type = reader.ReadUInt32();
            reader.ReadUInt64(); // sh_flags
            reader.ReadUInt64(); // sh_addr
            var offset = reader.ReadUInt64();
            var size = reader.ReadUInt64();
            var link = reader.ReadUInt32();
            reader.ReadUInt32(); // sh_info
            reader.ReadUInt64(); // sh_addralign
            var entsize = reader.ReadUInt64();
            sections[i] = (type, offset, size, link, entsize);
        }

        // .symtab is a superset of .dynsym when present, but read both so either works.
        foreach (var tableType in new[] { SHT_SYMTAB, SHT_DYNSYM })
        {
            foreach (var section in sections)
            {
                if (section.Type != tableType || section.EntSize < 24 || section.Link >= sections.Length)
                    continue;

                var strings = sections[section.Link];
                stream.Position = (long)strings.Offset;
                var stringTable = reader.ReadBytes(checked((int)strings.Size));
                stream.Position = (long)section.Offset;
                var symbols = reader.ReadBytes(checked((int)section.Size));

                for (var offset = 0; offset + 24 <= symbols.Length; offset += (int)section.EntSize)
                {
                    var nameOffset = BitConverter.ToUInt32(symbols, offset);
                    var sectionIndex = BitConverter.ToUInt16(symbols, offset + 6);
                    var value = BitConverter.ToUInt64(symbols, offset + 8);
                    var size = BitConverter.ToUInt64(symbols, offset + 16);
                    if (nameOffset == 0 || sectionIndex == 0 || value == 0 || nameOffset >= stringTable.Length)
                        continue;

                    var remaining = stringTable.AsSpan((int)nameOffset);
                    foreach (var (name, bytes) in wanted)
                    {
                        if (remaining.Length > bytes.Length && remaining[bytes.Length] == 0 && remaining.StartsWith(bytes) &&
                            !result.ContainsKey(name))
                            result[name] = (value, size);
                    }
                }
            }
        }

        return result;
    }
}
