using System.Text.Json;
using System.Text.Json.Serialization;
using Iced.Intel;

namespace SignatureLab;

internal sealed class Hints
{
    public Dictionary<string, string> VTables { get; init; } = [];
    public Dictionary<string, Dictionary<string, GlobalHint>> Globals { get; init; } = [];

    public static Hints Read(string path)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false
        };
        var hints = JsonSerializer.Deserialize<Hints>(File.ReadAllText(path), options);
        if (hints == null || hints.VTables.Any(x => string.IsNullOrWhiteSpace(x.Key) || string.IsNullOrWhiteSpace(x.Value)) ||
            hints.Globals.Any(g => g.Key is not ("linux" or "windows") || g.Value == null ||
                g.Value.Any(x => string.IsNullOrWhiteSpace(x.Key) || string.IsNullOrWhiteSpace(x.Value?.NearString) ||
                                 x.Value.NearString.Contains('\0') || x.Value.VTable?.Trim() == "")))
            throw new InvalidDataException("Invalid hint configuration.");
        return hints;
    }
}

internal record GlobalMatch(int Position, ulong Address, int? Slot);

internal record GlobalHint(string NearString, string? VTable = null, bool LoadAndTestAfterString = false)
{
    public GlobalMatch? Find(Server server, int[] pattern, int[] hits)
    {
        // Keep the caller's first instruction layout and remove its stale displacement.
        var decoder = Decoder.Create(64, pattern.Take(15).Select(b => (byte)Math.Max(0, b)).ToArray());
        var first = decoder.Decode();
        var offsets = decoder.GetConstantOffsets(first);
        if (first.MemoryBase != Register.RIP || offsets.DisplacementSize != 4 ||
            pattern.AsSpan(0, offsets.DisplacementOffset).Contains(-1)) return null;
        if (LoadAndTestAfterString && (first.Code != Code.Mov_r64_rm64 || first.Length != 7)) return null;
        var prefix = pattern[..first.Length];
        Array.Fill(prefix, -1, offsets.DisplacementOffset, offsets.DisplacementSize);

        byte[] label = System.Text.Encoding.UTF8.GetBytes(NearString + "\0");
        bool IsLabel(ulong address) => server.Constants.Any(s => address >= s.Rva && address - s.Rva < (ulong)s.Data.Length &&
            s.Data.Span[(int)(address - s.Rva)..].StartsWith(label));
        var sites = LoadAndTestAfterString ? LoadsAfterString(server, IsLabel) : Pattern.Scan(server.Code, prefix);
        var matches = new List<GlobalMatch>();
        foreach (int p in sites)
        {
            var refs = References(server, p);
            if (refs.Count < (LoadAndTestAfterString ? 1 : 3)) continue;
            ulong global = refs[0];
            if (!server.Writable.Any(s => global >= s.Rva && s.Size >= 8 && global - s.Rva <= s.Size - 8)) continue;
            if (!LoadAndTestAfterString && (!refs.Skip(1).Contains(global) || !refs.Any(IsLabel))) continue;

            int? slot = null;
            if (VTable != null)
            {
                if (!server.Tables.TryGetValue(VTable, out var table)) return null;
                var slots = Enumerable.Range(0, table.Length).Where(i => References(server, table[i]).Contains(global));
                if (slots.Take(2).ToArray() is not [var index]) continue;
                slot = index;
            }
            matches.Add(new(p, global, slot));
        }
        if (matches is not [var match]) return null;
        if (hits.Length > 0 && (LoadAndTestAfterString ? !hits.Contains(match.Position) :
            !hits.Any(p => References(server, p).FirstOrDefault() == match.Address))) return null;
        return match;
    }

    private static int[] LoadsAfterString(Server server, Func<ulong, bool> isLabel)
    {
        var reader = new ByteArrayCodeReader(server.Code);
        var decoder = Decoder.Create(64, reader);
        var sites = new HashSet<int>();
        // Prefilter RIP-relative LEA operands before decoding each string reference.
        foreach (int opcode in Pattern.Scan(server.Code, "8D ? ? ? ? ?"))
        {
            if (opcode == 0 || (server.Code[opcode + 1] & 0xC7) != 5) continue;
            reader.Position = opcode - 1;
            decoder.IP = (ulong)(server.Rva + reader.Position);
            var lea = decoder.Decode();
            if (lea.Code != Code.Lea_r64_m || lea.MemoryBase != Register.RIP || !isLabel(lea.IPRelativeMemoryAddress)) continue;
            Instruction previous = default;
            while (reader.CanReadByte && decoder.IP < lea.NextIP + 128)
            {
                var op = decoder.Decode();
                if (op.IsInvalid || op.Mnemonic == Mnemonic.Int3 ||
                    op.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch) break;
                if (previous.Code == Code.Mov_r64_rm64 && previous.MemoryBase == Register.RIP && previous.Length == 7 &&
                    op.Code == Code.Test_rm64_r64 && op.Op0Register == previous.Op0Register && op.Op1Register == previous.Op0Register)
                    sites.Add((int)previous.IP - server.Rva);
                previous = op;
            }
        }
        return [.. sites];
    }

    private static List<ulong> References(Server server, int p)
    {
        var reader = new ByteArrayCodeReader(server.Code, p, Math.Min(96, server.Code.Length - p));
        var decoder = Decoder.Create(64, reader, (ulong)server.Rva + (ulong)p);
        List<ulong> addresses = [];
        foreach (var op in decoder)
        {
            if (op.IsInvalid || op.Mnemonic == Mnemonic.Int3) break;
            if (op.MemoryBase == Register.RIP) addresses.Add(op.IPRelativeMemoryAddress);
            if (op.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch)
                break;
        }
        return addresses;
    }
}
