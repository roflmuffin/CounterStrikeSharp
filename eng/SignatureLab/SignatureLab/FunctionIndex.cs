using Iced.Intel;

namespace SignatureLab;

internal record Candidate(int Position, double Score);

internal sealed class FunctionIndex
{
    private readonly Dictionary<ulong, double> weights = [];
    private readonly List<(int Position, ulong[] Terms, double Norm)> functions = [];
    private readonly double unseen;

    public FunctionIndex(Server server)
    {
        foreach (int position in server.Entries)
        {
            var terms = Describe(server.Code, position);
            if (terms.Length == 0) continue;
            foreach (var term in terms)
                weights[term] = weights.GetValueOrDefault(term) + 1;
            functions.Add((position, terms, 0));
        }

        // Binary term frequency and squared inverse document frequency for cosine similarity.
        unseen = Math.Pow(Math.Log(1 + functions.Count), 2);
        foreach (var (term, count) in weights)
            weights[term] = Math.Pow(Math.Log((1 + functions.Count) / count), 2);

        for (int i = 0; i < functions.Count; i++)
        {
            var (position, terms, _) = functions[i];
            functions[i] = (position, terms, Math.Sqrt(terms.Sum(t => weights[t])));
        }
    }

    public Candidate[] Rank(byte[] source, int position)
    {
        var query = Describe(source, position).ToDictionary(t => t, t => weights.GetValueOrDefault(t, unseen));
        double norm = Math.Sqrt(query.Values.Sum());
        List<Candidate> hits = [];
        foreach (var (target, terms, length) in functions)
        {
            double dot = 0;
            foreach (var term in terms) dot += query.GetValueOrDefault(term);
            if (dot > 0) hits.Add(new(target, dot / (norm * length)));
        }
        return hits.OrderByDescending(c => c.Score).Take(3).ToArray();
    }

    public static double Similarity(HashSet<ulong> left, HashSet<ulong> right)
    {
        if (left.Count == 0 || right.Count == 0) return 0;
        return 2.0 * left.Count(right.Contains) / (left.Count + right.Count);
    }

    public static ulong[] Describe(byte[] code, int position)
    {
        var reader = new ByteArrayCodeReader(code, position, Math.Min(512, code.Length - position));
        var decoder = Decoder.Create(64, reader);
        HashSet<ulong> terms = [];
        ulong window = 0;
        int count = 0;
        foreach (var op in decoder)
        {
            if (op.IsInvalid || op.Mnemonic == Mnemonic.Int3) break;
            if (op.Mnemonic == Mnemonic.Nop) continue;
            // Instruction forms retain operand sizes but ignore register allocation and relocations.
            ulong token = (ulong)op.Code | (op.IsIPRelativeMemoryOperand ? 1UL << 15 : 0);
            window = ((window << 16) | token) & 0xffff_ffff_ffff;
            if (++count >= 3) terms.Add(window);
            if (count >= 112 || op.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch)
                break;
        }
        if (count is 1 or 2) terms.Add(window);
        return terms.ToArray();
    }
}
