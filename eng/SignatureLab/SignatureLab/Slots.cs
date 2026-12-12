using System.Text.Json.Nodes;

namespace SignatureLab;

internal record SlotFinding(string Name, string Type, string Status, int Before, int? Candidate,
                            double Similarity, int Neighbors, string? Reason,
                            string? BeforeRva = null, SlotCandidate[]? Candidates = null);
internal record SlotCandidate(int Slot, string Rva, double Similarity, int Neighbors, bool Verified);

internal static class Slots
{
    public static List<SlotFinding> Run(Server old, Server updated, JsonObject gamedata,
                                        IReadOnlyDictionary<string, string> methods)
    {
        List<SlotFinding> results = [];
        foreach (var (name, type) in methods)
        {
            if (gamedata[name]?["offsets"] is not JsonObject offsets || offsets[old.Platform] == null) continue;
            int slot = offsets[old.Platform]!.GetValue<int>();
            if (!old.Tables.TryGetValue(type, out var before) || !updated.Tables.TryGetValue(type, out var after) ||
                slot < 0 || slot >= before.Length)
            {
                results.Add(new(name, type, "review", slot, null, 0, 0, "table or slot unavailable"));
                continue;
            }
            var left = before.Select(p => FunctionIndex.Describe(old.Code, p).ToHashSet()).ToArray();
            var right = after.Select(p => FunctionIndex.Describe(updated.Code, p).ToHashSet()).ToArray();
            var ranked = Rank(left, slot, right);
            var match = ranked[0];
            var back = Rank(right, match.Slot, left);
            bool duplicate = left.Count(x => x.SetEquals(left[slot])) > 1 ||
                             right.Count(x => x.SetEquals(right[match.Slot])) > 1;
            string? reason = !Strong(ranked) ? "weak or ambiguous slot" :
                !Strong(back) || back[0].Slot != slot ? "reverse slot match failed" : null;
            // A full neighborhood can confirm an existing duplicate, but cannot establish a move.
            if (duplicate && (reason != null || match.Slot != slot || match.Similarity != 1 || match.Neighbors != 6))
                reason = "duplicate method body";
            string status = reason != null ? "review" : slot == match.Slot ? "unchanged" : "proposed";
            if (status == "proposed") offsets[old.Platform] = match.Slot;
            var candidates = ranked.Select(c =>
            {
                bool verified = false;
                if (reason == "weak or ambiguous slot" && c.Similarity >= 0.65 && c.Neighbors >= 2 &&
                    right.Count(x => x.SetEquals(right[c.Slot])) == 1)
                {
                    var reverse = Rank(right, c.Slot, left);
                    verified = Strong(reverse) && reverse[0].Slot == slot;
                }
                return new SlotCandidate(c.Slot, updated.Address(after[c.Slot]),
                    Math.Round(c.Similarity, 4), c.Neighbors, verified);
            }).ToArray();
            results.Add(new(name, type, status, slot, match.Slot, candidates[0].Similarity, match.Neighbors, reason,
                            old.Address(before[slot]), candidates));
        }
        return results;
    }

    private record RankedSlot(int Slot, double Similarity, int Neighbors, double Score);

    private static bool Strong(RankedSlot[] ranked) =>
        ranked.Length >= 2 && ranked[0].Similarity >= 0.65 && ranked[0].Neighbors >= 2 &&
        ranked[0].Score - ranked[1].Score >= 0.15;

    private static RankedSlot[] Rank(
        HashSet<ulong>[] source, int slot, HashSet<ulong>[] target)
    {
        return Enumerable.Range(0, target.Length).Select(i =>
        {
            double similarity = FunctionIndex.Similarity(source[slot], target[i]);
            int neighbors = 0;
            for (int d = -3; d <= 3; d++)
            {
                if (d == 0 || slot + d < 0 || slot + d >= source.Length || i + d < 0 || i + d >= target.Length)
                    continue;
                if (FunctionIndex.Similarity(source[slot + d], target[i + d]) >= 0.75) neighbors++;
            }
            return new RankedSlot(i, similarity, neighbors, similarity + 0.1 * neighbors);
        }).OrderByDescending(x => x.Score).Take(3).ToArray();
    }
}
