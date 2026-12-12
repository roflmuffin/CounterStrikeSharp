using System.Text.Json;
using System.Text.Json.Nodes;

namespace SignatureLab;

internal record Analysis(string Platform, string Baseline, string Target, List<Finding> Findings, List<SlotFinding> Slots)
{
    public static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    public static Analysis Run(string source, string target, JsonObject data, Hints hints, string output)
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
        return report;
    }

    public IEnumerable<Entry> Cases()
    {
        foreach (var row in Findings.Where(f => f.Status != "unchanged"))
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
        foreach (var slot in Slots.Where(s => s.Status != "unchanged"))
        {
            Site[] before = slot.BeforeRva == null ? [] : [new(slot.BeforeRva, Slot: slot.Before)];
            var after = slot.Candidates?.Select(c => new Site(c.Rva, c.Similarity, c.Slot, c.Neighbors, c.Verified)).ToArray();
            yield return new(slot.Name, Platform, "Vtable", slot.Status, slot.Reason, before, after ?? []);
        }
    }
}

internal record Site(string Rva, double? Score = null, int? Slot = null, int? Neighbors = null, bool Verified = false,
                     string? VerifiedPattern = null, bool Interior = false, bool OriginalHit = false)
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

    public Entry Merge(JsonObject reference, JsonObject current)
    {
        string field = Kind == "Signature" ? "signatures" : "offsets";
        var entry = current[Name]?[field];
        JsonNode? value = Kind == "Signature" ? JsonValue.Create(Replacement) : JsonValue.Create(After.FirstOrDefault()?.Slot);
        if (Status == "proposed" && JsonNode.DeepEquals(entry?[Platform], value))
            return this with { Status = "unchanged" };
        if (!JsonNode.DeepEquals(entry?[Platform], reference[Name]![field]![Platform]) ||
            Kind == "Signature" && (string?)entry?["library"] != "server")
            return this with { Status = "review", Reason = "repository value diverged from baseline" };
        if (Status == "proposed") entry![Platform] = value;
        return this;
    }
}

internal static class Sync
{
    public const string Config = "configs/addons/counterstrikesharp/gamedata/gamedata.json";

    public static int Update(string output, string? reference)
    {
        if (Path.Exists(output)) throw new IOException("Choose a new output directory.");
        var baseline = Manifest.Read("baseline.csv").Single();
        var target = Manifest.PublicBuild();
        var hints = Hints.Read("SignatureLab/hints.json");
        string original = File.ReadAllText(Path.Combine("../..", Config));
        var current = JsonNode.Parse(original)!.AsObject();
        var pinned = reference == null ? current.DeepClone().AsObject() : JsonNode.Parse(File.ReadAllText(reference))!.AsObject();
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
            var report = Analysis.Run(source, file, pinned.DeepClone().AsObject(), hints, Path.Combine(output, platform));
            if (report.Platform != platform) throw new InvalidDataException("Unexpected server platform.");
            var cases = report.Cases().Select(c => c.Merge(pinned, current)).Where(c => c.Status != "unchanged").ToArray();
            Ghidra.Attach(source, report.Baseline, cases.SelectMany(c => c.Before).ToArray());
            Ghidra.Attach(file, report.Target, cases.SelectMany(c => c.After).ToArray());
            review.Entries.AddRange(cases);
        }
        string proposal = review.Entries.Any(e => e.Status == "proposed") ? current.ToJsonString(Analysis.Format) + "\n" : original;
        File.WriteAllText(Path.Combine(output, "gamedata.proposed.json"), proposal);
        review.Save(output);
        return review.Entries.Any(e => e.Status == "review") ? 1 : 0;
    }
}
