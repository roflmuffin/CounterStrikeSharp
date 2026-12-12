using Iced.Intel;

namespace SignatureLab;

internal static class BinExport
{
    // Only emit the graphs, mnemonics and bytes BinDiff needs. Field numbers follow google/binexport/binexport2.proto.
    public static void Write(Server server, string path)
    {
        var reader = new ByteArrayCodeReader(server.Code);
        var decoder = Decoder.Create(64, reader);
        Instruction Decode(int position)
        {
            reader.Position = position;
            decoder.IP = (ulong)(server.Rva + position);
            return decoder.Decode();
        }

        var starts = server.Entries.Where(p => Decode(p) is { IsInvalid: false, Mnemonic: not Mnemonic.Int3 }).ToArray();
        var vertices = starts.Index().ToDictionary(pair => pair.Item, pair => pair.Index);
        using var export = new Message(File.Create(path));
        using var calls = new Message();
        using var flow = new Message();
        using var block = new Message();
        using var part = new Message();
        part.Text(1, Path.GetFileNameWithoutExtension(path));
        part.Text(2, server.Sha256);
        part.Text(3, "x86-64");
        export.Add(1, part);
        part.Number(1, server.Rva);
        part.Number(2, server.Code.Length);
        part.Number(3, 1);
        part.Number(5, 1);
        export.Add(13, part);
        foreach (int p in starts)
        {
            part.Number(1, server.Rva + p);
            calls.Add(1, part);
        }

        Dictionary<Mnemonic, int> mnemonics = [];
        Dictionary<int, Instruction> decoded = [];
        Stack<int> work = [];
        HashSet<int> leaders = [], targets = [];
        Dictionary<int, int> blocks = [];
        List<int> ordered = [];
        int instructions = 0, blockCount = 0;
        foreach (var (n, start) in starts.Index())
        {
            // shortcut: bound each walk at the next inferred entry, revisit if indirect jumps need jump table recovery.
            int end = n + 1 < starts.Length ? starts[n + 1] : server.Code.Length;
            decoded.Clear();
            leaders.Clear();
            blocks.Clear();
            ordered.Clear();
            targets.Clear();
            void Schedule(int p)
            {
                if (p >= start && p < end && leaders.Add(p)) work.Push(p);
            }
            Schedule(start);
            while (work.TryPop(out int p))
            {
                while (p < end && !decoded.ContainsKey(p))
                {
                    var op = Decode(p);
                    if (op.IsInvalid || op.Mnemonic == Mnemonic.Int3) break;
                    decoded.Add(p, op);
                    ordered.Add(p);
                    p += op.Length;
                    if (op.FlowControl is FlowControl.UnconditionalBranch or FlowControl.ConditionalBranch)
                    {
                        Schedule((int)op.NearBranchTarget - server.Rva);
                        if (op.FlowControl == FlowControl.ConditionalBranch) Schedule(p);
                        break;
                    }
                    if (op.FlowControl is FlowControl.Return or FlowControl.IndirectBranch or FlowControl.Interrupt or FlowControl.Exception)
                        break;
                }
            }

            // Branches can split an already decoded block. Assign global block IDs after all leaders are known.
            ordered.Sort();
            flow.Number(3, blockCount);
            int previousEnd = -1;
            foreach (int p in ordered)
            {
                if (leaders.Contains(p) || previousEnd != p)
                {
                    blocks.Add(p, blockCount);
                    flow.Number(1, blockCount++);
                }
                previousEnd = p + decoded[p].Length;
            }

            int first = instructions, id = -1;
            foreach (var (i, p) in ordered.Index())
            {
                var op = decoded[p];
                if (blocks.TryGetValue(p, out int current))
                {
                    first = instructions;
                    id = current;
                    part.Number(1, server.Rva + p);
                }
                int branch = (int)op.NearBranchTarget - server.Rva;
                if ((op.FlowControl == FlowControl.Call || op.FlowControl == FlowControl.UnconditionalBranch && branch != start) &&
                    vertices.TryGetValue(branch, out int target))
                {
                    part.Number(2, server.Rva + branch);
                    targets.Add(target);
                }
                if (!mnemonics.TryGetValue(op.Mnemonic, out int mnemonic))
                    mnemonics.Add(op.Mnemonic, mnemonic = mnemonics.Count);
                part.Number(3, mnemonic);
                part.Bytes(5, server.Code.AsSpan(p, op.Length));
                export.Add(5, part);
                instructions++;

                if (i + 1 < ordered.Count && !blocks.ContainsKey(ordered[i + 1])) continue;
                part.Number(1, first);
                part.Number(2, instructions);
                block.Add(1, part);
                export.Add(6, block);
                void Edge(int address, int type)
                {
                    if (!blocks.TryGetValue(address, out int destination)) return;
                    part.Number(1, id);
                    part.Number(2, destination);
                    part.Number(3, type);
                    if (destination <= id) part.Number(4, 1);
                    flow.Add(2, part);
                }
                if (op.FlowControl == FlowControl.ConditionalBranch)
                {
                    Edge(branch, 1);
                    if (branch != p + op.Length) Edge(p + op.Length, 2);
                }
                else if (op.FlowControl == FlowControl.UnconditionalBranch) Edge(branch, 3);
                else if (op.FlowControl is FlowControl.Next or FlowControl.Call or FlowControl.IndirectCall) Edge(p + op.Length, 3);
            }
            foreach (int target in targets)
            {
                part.Number(1, n);
                part.Number(2, target);
                calls.Add(2, part);
            }
            export.Add(7, flow);
        }
        export.Add(8, calls);
        foreach (var (mnemonic, _) in mnemonics.OrderBy(pair => pair.Value))
        {
            part.Text(1, mnemonic.ToString().ToLowerInvariant());
            export.Add(4, part);
        }
    }

    // Stream the root protobuf and reuse the nested buffers across millions of instructions.
    private sealed class Message(Stream stream) : BinaryWriter(stream)
    {
        public Message() : this(new MemoryStream()) { }

        public void Number(int field, int value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Write7BitEncodedInt(field << 3);
            Write7BitEncodedInt(value);
        }

        public void Text(int field, string value) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(value));

        public void Bytes(int field, ReadOnlySpan<byte> bytes)
        {
            Write7BitEncodedInt((field << 3) | 2);
            Write7BitEncodedInt(bytes.Length);
            Write(bytes);
        }

        public void Add(int field, Message child)
        {
            var buffer = (MemoryStream)child.BaseStream;
            Bytes(field, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            buffer.SetLength(0);
        }
    }
}
