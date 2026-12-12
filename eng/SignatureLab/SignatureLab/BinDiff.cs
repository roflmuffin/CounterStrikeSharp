using System.ComponentModel;
using System.Text.Json;

namespace SignatureLab;

internal record BinDiffEvidence(double? Similarity = null, double? Confidence = null, int? SlotShift = null);

internal static class BinDiff
{
    internal record Match(int Source, int Target, double Similarity, double Confidence);

    public static void Attach(Server source, Server target, Hints hints, Entry[] entries, string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || source.Sha256 == target.Sha256 || source.Platform != target.Platform) return;
        var requests = entries.Index().Where(pair => pair.Item is
        {
            Status: "review", Truncated: false, Before: [{ Interior: false }],
            Reason: "weak or ambiguous match" or "weak or ambiguous slot" or "duplicate method body"
        }).ToArray();
        if (requests.Length == 0) return;

        HashSet<int> addresses = [];
        foreach (var (_, entry) in requests)
        {
            var site = entry.Before[0];
            addresses.Add(Convert.ToInt32(site.Rva, 16));
            if (site.Slot is not int slot) continue;
            var table = source.Tables[hints.VTables[entry.Name]];
            for (int i = Math.Max(0, slot - 6); i <= Math.Min(slot + 6, table.Length - 1); i++)
                addresses.Add(source.Rva + table[i]);
        }

        try
        {
            Console.WriteLine($"Comparing {requests.Length} unresolved {target.Platform} entries with BinDiff.");
            var tmp = Directory.CreateTempSubdirectory();
            try
            {
                string before = Path.Combine(tmp.FullName, "old.BinExport");
                string after = Path.Combine(tmp.FullName, "new.BinExport");
                BinExport.Write(source, before);
                BinExport.Write(target, after);
                Tool.Run(Path.GetFullPath(executable), tmp.FullName, 600, "--output_dir=" + tmp.FullName, before, after);
                var matches = Read(Path.Combine(tmp.FullName, "old_vs_new.BinDiff"), source, target, addresses);
                foreach (var (index, entry) in requests)
                    entries[index] = Annotate(entry, source, target, hints, matches);
                Console.WriteLine($"BinDiff supplied evidence for {entries.Count(e => e.After.Any(s => s.BinDiff != null))} entries.");
            }
            finally { tmp.Delete(true); }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                    Win32Exception or TimeoutException or JsonException)
        {
            Console.WriteLine($"BinDiff unavailable for {target.Platform}. Keeping local results. {ex.Message}");
        }
    }

    internal static Dictionary<int, Match> Read(string path, Server source, Server target, HashSet<int> addresses)
    {
        string dir = Path.GetDirectoryName(path)!;
        var hashes = Tool.Run("sqlite3", dir, 30, "-batch", "-readonly", "-noheader", path,
                              "SELECT hash FROM file ORDER BY id");
        var json = Tool.Run("sqlite3", dir, 30, "-batch", "-readonly", "-json", path, $"""
            SELECT address1 AS Source, address2 AS Target, similarity AS Similarity, confidence AS Confidence
            FROM function WHERE address1 IN ({string.Join(',', addresses)})
            """);
        return Parse(hashes, json, source, target, addresses);
    }

    internal static Dictionary<int, Match> Parse(string hashes, string json, Server source, Server target, HashSet<int> addresses)
    {
        if (!hashes.ReplaceLineEndings("\n").TrimEnd().Split('\n').SequenceEqual([source.Sha256, target.Sha256]))
            throw new InvalidDataException("BinDiff input hashes do not match this server pair.");
        Dictionary<int, Match> matches = [];
        HashSet<int> targets = [];
        if (string.IsNullOrWhiteSpace(json)) return matches;
        var options = new JsonSerializerOptions { RespectRequiredConstructorParameters = true };
        var rows = JsonSerializer.Deserialize<Match[]>(json, options) ?? throw new InvalidDataException("Missing BinDiff rows.");
        foreach (var row in rows)
        {
            if (row == null || !addresses.Contains(row.Source) || Array.BinarySearch(source.Entries, row.Source - source.Rva) < 0 ||
                Array.BinarySearch(target.Entries, row.Target - target.Rva) < 0 ||
                row.Similarity is < 0 or > 1 || row.Confidence is < 0 or > 1 ||
                !matches.TryAdd(row.Source, row) || !targets.Add(row.Target))
                throw new InvalidDataException("Invalid or ambiguous BinDiff function mapping.");
        }
        return matches;
    }

    internal static Entry Annotate(Entry entry, Server source, Server target, Hints hints, IReadOnlyDictionary<int, Match> matches)
    {
        var before = entry.Before.Single();
        var sites = entry.After.ToList();
        // Keep local ranks and eligibility. A structural match alone cannot authorize a repair.
        void Add(string rva, int? slot, Match? direct, int? shift)
        {
            int i = sites.FindIndex(s => s.Rva == rva && s.Slot == slot);
            var site = i < 0 ? new Site(rva, Slot: slot) : sites[i];
            var evidence = new BinDiffEvidence(direct?.Similarity ?? site.BinDiff?.Similarity,
                direct?.Confidence ?? site.BinDiff?.Confidence, shift);
            if (i < 0) sites.Add(site with { BinDiff = evidence });
            else sites[i] = site with { BinDiff = evidence };
        }

        matches.TryGetValue(Convert.ToInt32(before.Rva, 16), out var match);
        if (before.Slot is not int slot)
        {
            if (match != null) Add($"0x{match.Target:x}", null, match, null);
        }
        else
        {
            string type = hints.VTables[entry.Name];
            var left = source.Tables[type];
            var right = target.Tables[type];
            int UniqueSlot(int rva)
            {
                int position = rva - target.Rva;
                int index = Array.IndexOf(right, position);
                return index == Array.LastIndexOf(right, position) ? index : -1;
            }
            if (match != null)
            {
                int index = UniqueSlot(match.Target);
                if (index >= 0) Add(target.Address(right[index]), index, match, null);
            }

            int? Shift(int direction)
            {
                for (int distance = 1; distance <= 6; distance++)
                {
                    int i = slot + direction * distance;
                    if (i < 0 || i >= left.Length) break;
                    if (Array.IndexOf(left, left[i]) != Array.LastIndexOf(left, left[i]) ||
                        !matches.TryGetValue(source.Rva + left[i], out var anchor) || anchor.Confidence < 0.90) continue;
                    int j = UniqueSlot(anchor.Target);
                    if (j >= 0) return j - i;
                }
                return null;
            }

            if (Shift(-1) is int delta && Shift(1) == delta && slot + delta >= 0 && slot + delta < right.Length)
                Add(target.Address(right[slot + delta]), slot + delta, null, delta);
        }
        return entry with { After = [.. sites] };
    }
}
