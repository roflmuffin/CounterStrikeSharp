using System.Text.Json;
using System.Text.Json.Nodes;

namespace SignatureLab;

internal record Analysis(string Platform, string Baseline, string Target, List<Finding> Findings, List<SlotFinding> Slots)
{
    public static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    public static (Analysis Report, Server Original, Server Updated) Run(string source, string target, JsonObject data, Hints hints, string output)
    {
        if (Path.Exists(output)) throw new IOException("Choose a new output directory.");
        var old = Server.Read(File.ReadAllBytes(source), hints);
        var updated = Server.Read(File.ReadAllBytes(target), hints);
        var findings = Repair.Run(old, updated, data, hints.Globals.GetValueOrDefault(old.Platform));
        var slots = SignatureLab.Slots.Run(old, updated, data, hints.VTables);
        if (slots.Count == 0 && findings.Count == 0)
            throw new InvalidDataException($"No supported server entries for {old.Platform}.");
        var report = new Analysis(old.Platform, old.Sha256, updated.Sha256, findings, slots);
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "report.json"), JsonSerializer.Serialize(report, Format) + "\n");
        File.WriteAllText(Path.Combine(output, "gamedata.proposed.json"), data.ToJsonString(Format) + "\n");
        return (report, old, updated);
    }

    public IEnumerable<Entry> Cases()
    {
        foreach (var row in Findings)
        {
            bool interior = row.Reason == "unconfirmed baseline entry";
            var before = row.Before.Take(4).Select(rva => new Site(rva, Interior: interior)).ToArray();
            var after = row.Candidates.Select(c => new Site(c.Rva, c.Score, VerifiedPattern: c.VerifiedPattern)).ToList();
            if (row.Evidence is { } global)
            {
                before = [new(global.BeforeSiteRva, Interior: true)];
                after = [new(global.SiteRva, Interior: true)];
            }
            else
            {
                foreach (string rva in row.After.Take(4))
                {
                    var index = after.FindIndex(site => site.Rva == rva);
                    if (index < 0) after.Add(new(rva, Interior: interior, OriginalHit: true));
                    else after[index] = after[index] with { OriginalHit = true };
                }
            }
            yield return new(row.Name, Platform, "Signature", row.Status, row.Reason, before, [.. after],
                             row.Before.Length > 4 || row.After.Length > 4, row.Replacement, row.Evidence);
        }
        foreach (var slot in Slots)
        {
            Site[] before = slot.BeforeRva == null ? [] : [new(slot.BeforeRva, Slot: slot.Before)];
            var after = slot.Candidates?.Select(c => new Site(c.Rva, c.Similarity, c.Slot, c.Neighbors, c.Verified)).ToArray();
            yield return new(slot.Name, Platform, "Vtable", slot.Status, slot.Reason, before, after ?? []);
        }
    }
}

internal record Site(string Rva, double? Score = null, int? Slot = null, int? Neighbors = null, bool Verified = false,
                     string? VerifiedPattern = null, bool Interior = false, bool OriginalHit = false, BinDiffEvidence? BinDiff = null)
{
    public Context? Context { get; set; }
}

internal record Entry(string Name, string Platform, string Kind, string Status, string? Reason, Site[] Before, Site[] After,
                      bool Truncated = false, string? Replacement = null, GlobalEvidence? Evidence = null,
                      int Selected = 0, Decision? Decision = null)
{
    public bool CanAdvance()
    {
        if (Status != "review") return true;
        if (Before.Length != 1 || Truncated) return false;
        if (Kind == "Signature")
            return After.Where(s => s.OriginalHit).ToArray() is [var hit] &&
                   (Reason == "unconfirmed baseline entry" || Reason == "weak or ambiguous match" && hit.Score == 1);
        return Reason is "duplicate method body" or "weak or ambiguous slot" &&
               After is [{ Score: 1, Neighbors: >= 2 }, ..] && After[0].Slot == Before[0].Slot;
    }

    public Entry Merge(JsonObject reference, JsonObject current, Server target)
    {
        string field = Kind == "Signature" ? "signatures" : "offsets";
        var entry = current[Name]?[field];
        if (entry?[Platform] is not { } repository)
            return this with { Status = "unchanged" };
        if (Kind == "Signature" && !JsonNode.DeepEquals(entry["library"], "server"))
            return this with { Status = "review", Reason = "repository signature requires the server library", Replacement = null };

        JsonNode? value = Kind == "Signature" ? JsonValue.Create(Replacement) : JsonValue.Create(After.FirstOrDefault()?.Slot);
        if (Status == "proposed" && JsonNode.DeepEquals(repository, value))
            return this with { Status = "unchanged" };

        if (Reason == "no baseline match" || !JsonNode.DeepEquals(repository, reference[Name]![field]![Platform]))
            return CheckRepository(repository, target);
        if (Status == "proposed") entry[Platform] = value;
        return this;
    }

    private Entry CheckRepository(JsonNode value, Server target)
    {
        Entry Unresolved(string reason) => this with { Status = "review", Reason = reason, Replacement = null };
        Site? match;
        if (Kind == "Signature")
        {
            if (value is not JsonValue signature || !signature.TryGetValue<string>(out var pattern))
                return Unresolved("invalid repository signature");
            try
            {
                var hits = Pattern.ScanCode(target, Pattern.Parse(pattern), out int total);
                if (total != 1) return Unresolved($"repository value matches the target {total} times");
                if (hits.Length == 0) return Unresolved("repository value matches outside the code section");
                match = new(target.Address(hits[0]));
            }
            catch (InvalidDataException)
            {
                return Unresolved("invalid repository signature");
            }
        }
        else
        {
            if (value is not JsonValue offset || !offset.TryGetValue<int>(out int slot))
                return Unresolved("invalid repository slot");
            match = After.FirstOrDefault(s => s.Slot == slot && (s.Verified || s is { Score: 1, Neighbors: >= 2 }));
            if (match == null) return Unresolved("repository slot is not a trusted target candidate");
        }
        return new(Name, Platform, Kind, "manual", "repository value matches the target", [], [match]);
    }
}

internal static class Sync
{
    public const string Config = "configs/addons/counterstrikesharp/gamedata/gamedata.json";

    public static JsonObject Reference(JsonObject pinned, JsonObject current)
    {
        var reference = pinned.DeepClone().AsObject();
        AddMissing(reference, current);
        return reference;

        static void AddMissing(JsonObject destination, JsonObject source)
        {
            foreach (var (key, value) in source)
            {
                if (destination[key] is JsonObject existing && value is JsonObject additions)
                    AddMissing(existing, additions);
                else if (destination[key] == null)
                    destination[key] = value?.DeepClone();
            }
        }
    }

    public static int Update(string output, string? referencePath)
    {
        if (Path.Exists(output)) throw new IOException("Choose a new output directory.");
        var baseline = Manifest.Read("baseline.csv").Single();
        var target = Manifest.PublicBuild();
        var hints = Hints.Read("SignatureLab/hints.json");
        string original = File.ReadAllText(Path.Combine("../..", Config));
        var current = JsonNode.Parse(original)!.AsObject();
        var pinned = referencePath == null ? current : JsonNode.Parse(File.ReadAllText(referencePath))!.AsObject();
        var reference = Reference(pinned, current);
        Directory.CreateDirectory(output);
        Manifest.Write(Path.Combine(output, "manifests.csv"), target);
        var review = new Review(baseline[0].Build, target[0].Build, []);
        bool same = baseline.SequenceEqual(target);
        foreach (var (old, updated) in baseline.Zip(target))
        {
            var source = old.Download();
            if (same) continue;
            var file = updated.Download();
            var platform = file.EndsWith(".dll") ? "windows" : "linux";
            var (report, originalServer, server) = Analysis.Run(source, file, reference.DeepClone().AsObject(), hints, Path.Combine(output, platform));
            if (report.Platform != platform) throw new InvalidDataException("Unexpected server platform.");
            var cases = report.Cases().Select(c => c.Merge(reference, current, server))
                              .Where(c => c.Status != "unchanged").ToArray();
            BinDiff.Attach(originalServer, server, hints, cases, Environment.GetEnvironmentVariable("BINDIFF"));
            var excerpts = cases.Where(c => c.Status != "manual");
            Ghidra.Attach(source, report.Baseline, excerpts.SelectMany(c => c.Before).ToArray());
            Ghidra.Attach(file, report.Target, excerpts.SelectMany(c => c.After).ToArray());
            review.Entries.AddRange(cases);
        }
        string proposal = review.Entries.Any(e => e.Status == "proposed") ? current.ToJsonString(Analysis.Format) + "\n" : original;
        File.WriteAllText(Path.Combine(output, "gamedata.proposed.json"), proposal);
        review.Save(output);
        return review.Entries.Any(e => e.Status == "review") ? 1 : 0;
    }
}
