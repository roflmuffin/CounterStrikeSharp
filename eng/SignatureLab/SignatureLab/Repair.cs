using System.Text.Json.Nodes;

namespace SignatureLab;

internal record Match(string Rva, double Score, string? VerifiedPattern = null);
internal record GlobalEvidence(string BeforeSiteRva, string SiteRva, string GlobalRva, string NearString, string? VTable, int? Slot);
internal record Finding(string Name, string Status, string[] Before, string[] After, Match[] Candidates,
                        string? Replacement = null, string? Reason = null, GlobalEvidence? Evidence = null);

internal static class Repair
{
    public static List<Finding> Run(Server old, Server updated, JsonObject gamedata,
                                    IReadOnlyDictionary<string, GlobalHint>? hints = null)
    {
        if (old.Platform != updated.Platform)
            throw new InvalidDataException("Server platforms differ.");
        var platform = old.Platform;
        var forward = new FunctionIndex(updated);
        FunctionIndex? reverse = null;
        List<Finding> results = [];
        foreach (var (name, item) in gamedata)
        {
            if (item?["signatures"] is not JsonObject signatures || (string?)signatures["library"] != "server" ||
                (string?)signatures[platform] is not string pattern || string.IsNullOrWhiteSpace(pattern)) continue;
            if (pattern.StartsWith('@'))
            {
                results.Add(new(name, "review", [], [], [], Reason: "symbol"));
                continue;
            }

            var bytes = Pattern.Parse(pattern);
            var before = Pattern.Scan(old.Code, bytes);
            var after = Pattern.ScanCode(updated, bytes, out int targetHits);
            var previous = before.Select(old.Address).ToArray();
            var current = after.Select(updated.Address).ToArray();
            Match[] ranked = [];
            string? reason = null;
            string? replacement = null;
            GlobalEvidence? evidence = null;
            if (hints != null && hints.TryGetValue(name, out var hint))
            {
                if (hint.Find(old, bytes, before) is not { } baseline) reason = "baseline global evidence missing or ambiguous";
                else if (hint.Find(updated, bytes, after) is not { } match)
                    reason = "target global evidence missing or ambiguous";
                else
                {
                    evidence = new(old.Address(baseline.Position), updated.Address(match.Position), $"0x{match.Address:x}", hint.NearString,
                                   hint.VTable, match.Slot);
                    if (after.Length != 1)
                    {
                        var extend = hint.LoadAndTestAfterString && after.Length > 1 ? bytes : null;
                        replacement = Pattern.Generate(updated, match.Position, extend);
                        if (replacement == null) reason = "no unique masked prefix";
                    }
                }
            }
            else if (before.Length == 0) reason = "no baseline match";
            else if (before.Length > 1) reason = "baseline not unique";
            else if (Array.BinarySearch(old.Entries, before[0]) < 0) reason = "unconfirmed baseline entry";
            else
            {
                var candidates = forward.Rank(old.Code, before[0]);
                ranked = candidates.Select(c => new Match(updated.Address(c.Position), Math.Round(c.Score, 4))).ToArray();
                if (!Confident(candidates)) reason = "weak or ambiguous match";
                else if (after.Length == 1 && after[0] != candidates[0].Position &&
                         FunctionIndex.Similarity(FunctionIndex.Describe(old.Code, before[0]).ToHashSet(),
                                                  FunctionIndex.Describe(updated.Code, after[0]).ToHashSet()) >= 0.5)
                    reason = "existing match remains plausible";
                else
                {
                    var target = candidates[0].Position;
                    if (after.Length != 1 || after[0] != target)
                    {
                        reverse ??= new FunctionIndex(old);
                        var back = reverse.Rank(updated.Code, target);
                        if (!Confident(back) || back[0].Position != before[0]) reason = "reverse match failed";
                        else
                        {
                            replacement = Pattern.Generate(updated, target);
                            if (replacement == null) reason = "no unique masked prefix";
                        }
                    }
                }
                if (reason == "weak or ambiguous match")
                {
                    for (int i = 0; i < candidates.Length && candidates[i].Score >= 0.5; i++)
                    {
                        int position = candidates[i].Position;
                        string? verified;
                        if (after.Length == 1 && after[0] == position)
                            verified = targetHits == 1 ? pattern : null;
                        else
                        {
                            if (after.Length == 1 || (ranked[0].Score == 1 && ranked[i].Score < 1)) continue;
                            reverse ??= new FunctionIndex(old);
                            var back = reverse.Rank(updated.Code, position);
                            if (!Confident(back) || back[0].Position != before[0]) continue;
                            verified = Pattern.Generate(updated, position);
                        }
                        ranked[i] = ranked[i] with { VerifiedPattern = verified };
                    }
                }
            }
            if (after.Length == 1 && targetHits > 1 && replacement == null &&
                reason is null or "unconfirmed baseline entry" or "weak or ambiguous match")
                reason = "target not unique";
            string status = reason != null ? "review" : replacement != null ? "proposed" : "unchanged";
            if (replacement != null) signatures[platform] = replacement;
            results.Add(new(name, status, previous, current, ranked, replacement, reason, evidence));
        }
        return results;
    }

    private static bool Confident(Candidate[] ranked) =>
        ranked.Length > 0 && ranked[0].Score >= 0.5 &&
        (ranked.Length == 1 || ranked[0].Score - ranked[1].Score >= 0.12);
}
