using System.Reflection.PortableExecutable;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace SignatureLab;

internal static class VTables
{
    public static void Read(Server server, byte[] file, PEHeaders? pe, IEnumerable<string> types)
    {
        byte[] names, tables;
        ulong nameBase, tableBase, imageBase = 0;
        if (pe == null)
        {
            int offset = checked((int)ReadUInt64LittleEndian(file.AsSpan(40)));
            int count = ReadUInt16LittleEndian(file.AsSpan(60));
            if (count == 0 || ReadUInt16LittleEndian(file.AsSpan(58)) != 64) return;
            var headers = file.AsSpan(offset, count * 64);
            var strings = Section(file, headers.Slice(ReadUInt16LittleEndian(file.AsSpan(62)) * 64, 64));
            var sections = new Dictionary<string, (byte[] Data, ulong Address)>();
            for (int i = 0; i < count; i++)
            {
                var header = headers.Slice(i * 64, 64);
                var label = strings.AsSpan(checked((int)ReadUInt32LittleEndian(header)));
                var name = Encoding.ASCII.GetString(label[..label.IndexOf((byte)0)]);
                if (name is ".rodata" or ".data.rel.ro" or ".rela.dyn")
                    sections.Add(name, (Section(file, header), ReadUInt64LittleEndian(header[16..])));
            }
            if (sections.Count != 3) return;
            (names, nameBase) = sections[".rodata"];
            (tables, tableBase) = sections[".data.rel.ro"];
            var relocations = sections[".rela.dyn"].Data;
            // Materialize only R_X86_64_RELATIVE pointers in the private copy of .data.rel.ro.
            for (int i = 0; i < relocations.Length; i += 24)
            {
                var entry = relocations.AsSpan(i, 24);
                ulong address = ReadUInt64LittleEndian(entry);
                if (ReadUInt64LittleEndian(entry[8..]) == 8 && address >= tableBase &&
                    address - tableBase + 8 <= (ulong)tables.Length)
                    entry[16..].CopyTo(tables.AsSpan((int)(address - tableBase)));
            }
        }
        else
        {
            var data = pe.SectionHeaders.SingleOrDefault(s => s.Name == ".data");
            var rdata = pe.SectionHeaders.SingleOrDefault(s => s.Name == ".rdata");
            if (data.SizeOfRawData == 0 || rdata.SizeOfRawData == 0) return;
            names = file.AsSpan(data.PointerToRawData, data.SizeOfRawData).ToArray();
            tables = file.AsSpan(rdata.PointerToRawData, rdata.SizeOfRawData).ToArray();
            nameBase = checked((ulong)data.VirtualAddress);
            tableBase = checked((ulong)rdata.VirtualAddress);
            imageBase = pe.PEHeader!.ImageBase;
        }

        ulong start = checked(imageBase + (ulong)server.Rva);
        foreach (var type in types.Distinct())
        {
            string name = pe == null ? $"{type.Length}{type}\0" : $".?AV{type}@@\0";
            HashSet<int> candidates = [];
            foreach (var pos in Find(names, Encoding.ASCII.GetBytes(name)))
            {
                if (pe == null)
                {
                    foreach (var field in Find(tables, BitConverter.GetBytes(nameBase + (ulong)pos)))
                    {
                        if (field < 8 || field % 8 != 0) continue;
                        ulong info = tableBase + (ulong)field - 8;
                        foreach (var reference in Find(tables, BitConverter.GetBytes(info)))
                            if (reference >= 8 && ReadInt64LittleEndian(tables.AsSpan(reference - 8)) == 0)
                                candidates.Add(reference + 8);
                    }
                }
                else
                {
                    // The primary MSVC locator has signature 1, zero offsets and a self RVA.
                    if (pos < 16) continue;
                    uint descriptor = checked((uint)(nameBase + (ulong)pos - 16));
                    foreach (int field in Find(tables, BitConverter.GetBytes(descriptor)))
                    {
                        int locator = field - 12;
                        if (locator < 0 || locator + 24 > tables.Length ||
                            ReadUInt64LittleEndian(tables.AsSpan(locator)) != 1 ||
                            ReadUInt32LittleEndian(tables.AsSpan(locator + 8)) != 0 ||
                            ReadUInt32LittleEndian(tables.AsSpan(locator + 20)) != tableBase + (ulong)locator) continue;
                        ulong info = imageBase + tableBase + (ulong)locator;
                        foreach (var reference in Find(tables, BitConverter.GetBytes(info)))
                            candidates.Add(reference + 8);
                    }
                }
            }
            List<int[]> valid = [];
            foreach (var first in candidates)
            {
                if (first % 8 != 0) continue;
                List<int> slots = [];
                for (int i = first; i <= tables.Length - 8; i += 8)
                {
                    ulong pointer = ReadUInt64LittleEndian(tables.AsSpan(i));
                    if (pointer < start || pointer - start >= (ulong)server.Code.Length) break;
                    slots.Add((int)(pointer - start));
                }
                if (slots.Count > 0) valid.Add(slots.ToArray());
            }
            if (valid.Count == 1) server.Tables[type] = valid[0];
        }
    }

    private static byte[] Section(byte[] file, ReadOnlySpan<byte> header)
    {
        int offset = checked((int)ReadUInt64LittleEndian(header[24..]));
        int size = checked((int)ReadUInt64LittleEndian(header[32..]));
        return file.AsSpan(offset, size).ToArray();
    }

    private static IEnumerable<int> Find(byte[] data, byte[] pattern)
    {
        for (int i = 0; i <= data.Length - pattern.Length; i++)
        {
            int delta = data.AsSpan(i).IndexOf(pattern);
            if (delta < 0) yield break;
            i += delta;
            yield return i;
        }
    }
}
