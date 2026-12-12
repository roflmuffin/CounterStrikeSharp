using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace SignatureLab;

internal record Server(string Platform, string Sha256, int Rva, byte[] Code, int[] Entries)
{
    public byte[] Image { get; init; } = Code;
    public int CodeOffset { get; init; }
    public Dictionary<string, int[]> Tables { get; } = [];
    public List<(ulong Rva, ReadOnlyMemory<byte> Data)> Constants { get; } = [];
    public List<(ulong Rva, ulong Size)> Writable { get; } = [];

    public static Server Read(byte[] file, Hints? hints = null)
    {
        List<(int Offset, int Address, int Size)> regions = [];
        List<(ulong Rva, ReadOnlyMemory<byte> Data)> constants = [];
        List<(ulong Rva, ulong Size)> writable = [];
        PEHeaders? pe = null;
        ulong imageBase = 0;
        bool linux = file.AsSpan().StartsWith("\u007fELF"u8);
        if (linux)
        {
            if (file.Length < 64 || file[4] != 2 || file[5] != 1 ||
                ReadUInt16LittleEndian(file.AsSpan(16)) != 3 || ReadUInt16LittleEndian(file.AsSpan(18)) != 62 ||
                ReadUInt16LittleEndian(file.AsSpan(54)) != 56)
                throw new InvalidDataException("Expected a little-endian x86-64 ELF shared object.");

            int table = checked((int)ReadUInt64LittleEndian(file.AsSpan(32)));
            int count = ReadUInt16LittleEndian(file.AsSpan(56));
            for (int i = 0; i < count; i++)
            {
                var header = file.AsSpan(checked(table + i * 56), 56);
                if (ReadUInt32LittleEndian(header) != 1) continue;
                var flags = ReadUInt32LittleEndian(header[4..]) & 7;
                int raw = checked((int)ReadUInt64LittleEndian(header[8..]));
                ulong address = ReadUInt64LittleEndian(header[16..]);
                int length = checked((int)ReadUInt64LittleEndian(header[32..]));
                if ((flags & 5) == 5) regions.Add((raw, checked((int)address), length));
                if (flags == 4) constants.Add((address, file.AsMemory(raw, length)));
                if (flags == 6) writable.Add((address, ReadUInt64LittleEndian(header[40..])));
            }
        }
        else
        {
            using var reader = new PEReader(new MemoryStream(file, writable: false));
            pe = reader.PEHeaders;
            if (pe.CoffHeader.Machine != Machine.Amd64 || pe.PEHeader?.Magic != PEMagic.PE32Plus || !pe.IsDll)
                throw new InvalidDataException("Expected an x86-64 PE DLL.");
            imageBase = pe.PEHeader.ImageBase;
            const SectionCharacteristics rx = SectionCharacteristics.MemExecute | SectionCharacteristics.MemRead;
            foreach (var section in pe.SectionHeaders)
            {
                var flags = section.SectionCharacteristics;
                var address = checked((ulong)section.VirtualAddress);
                if (flags.HasFlag(SectionCharacteristics.MemWrite))
                    writable.Add((address, checked((ulong)section.VirtualSize)));
                else if ((flags & rx) == SectionCharacteristics.MemRead)
                    constants.Add((address, file.AsMemory(section.PointerToRawData, section.SizeOfRawData)));
                if ((section.SectionCharacteristics & rx) == rx)
                    regions.Add((section.PointerToRawData, section.VirtualAddress,
                                 Math.Min(section.VirtualSize, section.SizeOfRawData)));
            }
        }

        if (regions.Count != 1 || regions[0].Size <= 0)
            throw new InvalidDataException("Expected one readable executable region.");
        var (offset, rva, size) = regions.Single();
        var code = file.AsSpan(offset, size).ToArray();
        var start = checked(imageBase + (ulong)rva);
        var end = checked(start + (ulong)size);

        // shortcut: aligned call targets and stored pointers approximate entries, revisit for unaligned builds.
        HashSet<int> entries = [];
        for (int i = 0; i <= code.Length - 5; i++)
        {
            if (code[i] != 0xE8) continue;
            long target = i + 5L + ReadInt32LittleEndian(code.AsSpan(i + 1));
            if (target >= 0 && target < size && (rva + target) % 16 == 0)
                entries.Add((int)target);
        }
        for (int i = 0; i <= file.Length - 8; i += 8)
        {
            if (i >= offset && i < offset + size) continue;
            ulong address = ReadUInt64LittleEndian(file.AsSpan(i));
            if (address >= start && address < end && address % 16 == 0)
                entries.Add((int)(address - start));
        }
        var server = new Server(linux ? "linux" : "windows", Convert.ToHexStringLower(SHA256.HashData(file)),
                                rva, code, entries.Order().ToArray())
        { Image = file, CodeOffset = offset };
        server.Constants.AddRange(constants);
        server.Writable.AddRange(writable);
        if (hints != null)
        {
            var types = hints.VTables.Values.Concat(hints.Globals.GetValueOrDefault(server.Platform, [])
                .Values.Select(h => h.VTable).OfType<string>());
            VTables.Read(server, file, pe, types);
        }
        return server;
    }

    public string Address(int position) => $"0x{checked(Rva + position):x}";
}
