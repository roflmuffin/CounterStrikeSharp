using System.Globalization;
using Iced.Intel;

namespace SignatureLab;

internal static class Pattern
{
    public static int[] Parse(string pattern)
    {
        bool escaped = pattern.StartsWith("\\x", StringComparison.Ordinal);
        var tokens = escaped ? pattern[2..].Split("\\x") : pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int[] bytes = new int[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (escaped ? token == "2A" : token is "?" or "??")
            {
                bytes[i] = -1;
                continue;
            }
            if (token.Length != 2 || !byte.TryParse(token, NumberStyles.AllowHexSpecifier, null, out var value))
                throw new InvalidDataException($"Invalid signature token '{token}'.");
            bytes[i] = value;
        }
        return bytes;
    }

    public static int[] Scan(byte[] code, string pattern) => Scan(code, Parse(pattern));

    public static int[] Scan(byte[] code, int[] bytes)
    {
        int anchor = 0, length = 0, run = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] < 0)
            {
                run = 0;
                continue;
            }
            if (++run > length)
            {
                length = run;
                anchor = i + 1 - run;
            }
        }
        if (length == 0) throw new InvalidDataException("Signature needs at least one fixed byte.");

        byte[] literal = bytes[anchor..(anchor + length)].Select(b => (byte)b).ToArray();
        List<int> hits = [];
        for (int pos = 0; pos <= code.Length - bytes.Length; pos++)
        {
            int next = code.AsSpan(pos + anchor).IndexOf(literal);
            if (next < 0 || pos + next > code.Length - bytes.Length) break;
            pos += next;
            int j = 0;
            while (j < bytes.Length && (bytes[j] < 0 || bytes[j] == code[pos + j])) j++;
            if (j == bytes.Length) hits.Add(pos);
        }
        return hits.ToArray();
    }

    public static int[] ScanCode(Server server, int[] pattern, out int totalHits)
    {
        var hits = Scan(server.Image, pattern);
        totalHits = hits.Length;
        return hits.Select(hit => hit - server.CodeOffset)
                   .Where(pos => pos >= 0 && pos <= server.Code.Length - pattern.Length).ToArray();
    }

    public static bool UniqueAt(Server server, int position, int[] pattern) =>
        Scan(server.Image, pattern) is [var hit] && hit == server.CodeOffset + position;

    public static string? Generate(Server server, int position, int[]? extend = null)
    {
        byte[] code = server.Code;
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(code, position, Math.Min(96, code.Length - position)));
        List<string> tokens = [];
        int fixedBytes = 0;
        foreach (var op in decoder)
        {
            if (op.IsInvalid || op.Mnemonic == Mnemonic.Int3) break;
            var constants = decoder.GetConstantOffsets(op);
            for (int i = 0; i < op.Length; i++)
            {
                if (i >= constants.DisplacementOffset && i < constants.DisplacementOffset + constants.DisplacementSize ||
                    i >= constants.ImmediateOffset && i < constants.ImmediateOffset + constants.ImmediateSize ||
                    i >= constants.ImmediateOffset2 && i < constants.ImmediateOffset2 + constants.ImmediateSize2)
                    tokens.Add("?");
                else
                {
                    tokens.Add(code[position + tokens.Count].ToString("X2"));
                    fixedBytes++;
                }
            }

            // An existing short pattern can be extended if every fixed byte is preserved.
            if (fixedBytes >= 12 || (extend != null && tokens.Count > extend.Length &&
                extend.Index().All(pair => pair.Item < 0 || tokens[pair.Index] == pair.Item.ToString("X2"))))
            {
                string pattern = string.Join(' ', tokens);
                if (UniqueAt(server, position, Parse(pattern))) return pattern;
            }
            if (op.FlowControl is FlowControl.Return or FlowControl.UnconditionalBranch or FlowControl.IndirectBranch) break;
        }
        return null;
    }
}
