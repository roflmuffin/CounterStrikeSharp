using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace SignatureLab;

internal static class Replay
{
    private static readonly Dictionary<string, string> Revisions = new()
    {
        ["19251152"] = "018bcba6556001c26ea0bdaf8b048008bf540597",
        ["21529689"] = "395b237dce74f4b1d933e8df3e5518818107b274",
        ["22627914"] = "03a452ca37f310d8a7d25c0370ef6787565f5116",
        ["24074625"] = "c6eff28141eddb48773307e2aa6a1adf9452de6f",
        ["25218825"] = "faa9782072ec2b41ef22efe58f829447f12ab051",
        ["26798866"] = "c1b3d1f386933d9cd9d9cb736e126cc93731374e",
        ["26879581"] = "c1b3d1f386933d9cd9d9cb736e126cc93731374e",
        ["27215354"] = "c1b3d1f386933d9cd9d9cb736e126cc93731374e"
    };

    // Independent whole-file check for the space-delimited patterns in the fixtures.
    internal static int[] Matches(byte[] binary, string pattern)
    {
        var bytes = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token is "?" or "??" ? -1 : Convert.ToInt32(token, 16)).ToArray();
        int fixedIndex = Array.FindIndex(bytes, b => b >= 0);
        if (fixedIndex < 0) throw new InvalidDataException("No fixed byte.");
        List<int> hits = [];
        for (int i = 0; i <= binary.Length - bytes.Length; i++)
        {
            int next = binary.AsSpan(i + fixedIndex).IndexOf((byte)bytes[fixedIndex]);
            if (next < 0 || i + next > binary.Length - bytes.Length) break;
            i += next;
            int j = 0;
            while (j < bytes.Length && (bytes[j] == -1 || bytes[j] == binary[i + j])) j++;
            if (j == bytes.Length) hits.Add(i);
        }
        return [.. hits];
    }

    public static async Task Run(string output)
    {
        if (Path.Exists(output)) throw new IOException("Choose a new output directory.");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory("reports/inputs");
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var inputs = new Dictionary<string, JsonObject>();
        var pairs = Manifest.Read("manifests.csv").ToDictionary(p => p[0].Build);
        foreach (var (build, rev) in Revisions)
        {
            foreach (var file in pairs[build]) file.Download();
            string path = $"reports/inputs/{rev[..8]}.json";
            if (!File.Exists(path))
            {
                string url = $"https://raw.githubusercontent.com/roflmuffin/CounterStrikeSharp/{rev}/{Sync.Config}";
                string raw = await client.GetStringAsync(url);
                JsonNode.Parse(raw)!.AsObject();
                File.WriteAllText(path, raw);
            }
            inputs[build] = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        }
        var hints = Hints.Read("SignatureLab/hints.json");
        var counts = new Dictionary<(string, string, string), int>();
        using var csv = new StreamWriter(Path.Combine(output, "results.csv"));
        csv.WriteLine("old,new,platform,kind,name,status,comparison,output_file_offsets_or_slot,reference_file_offsets_or_slot,reason");
        foreach (var (old, target) in Revisions.Keys.Zip(Revisions.Keys.Skip(1)))
            foreach (var (platform, name) in new[] { ("linux", "libserver.so"), ("windows", "server.dll") })
            {
                Console.WriteLine($"{old} -> {target} {platform}");
                string source = $"servers/{old}/{name}", file = $"servers/{target}/{name}";
                var expected = inputs[old].DeepClone().AsObject();
                var reference = inputs[target];
                var data = expected.DeepClone().AsObject();
                var (report, _, updated) = Analysis.Run(source, file, data, hints, Path.Combine(output, $"{target}-{platform}"));
                byte[] binary = updated.Image;
                if (report.Platform != platform || report.Target != Convert.ToHexStringLower(SHA256.HashData(binary)) ||
                    report.Baseline != Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))) ||
                    report.Findings.Count != expected.Count(kv => kv.Value!["signatures"] != null) || report.Slots.Count == 0)
                    throw new InvalidDataException($"Incomplete replay for {target} {platform}.");

                void Check(string kind, string symbol, string status, string? reason, string actual, string? truth, bool known)
                {
                    string verdict = !known ? "unverified" : actual == truth ? "agree" : "disagree";
                    var key = (kind, status, verdict);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    csv.WriteLine($"{old},{target},{platform},{kind},{symbol},{status},{verdict},{actual},{truth},{reason}");
                    if (status != "review" && verdict == "disagree" && (target, platform, symbol) is not
                        (("21529689", "windows", "CEntityInstance_AcceptInput") or ("26798866", "linux", "ClientPrint")))
                        throw new InvalidDataException($"Unexpected disagreement for {symbol}.");
                }

                foreach (var finding in report.Findings)
                {
                    var field = expected[finding.Name]!["signatures"]!;
                    if (finding.Status == "proposed") field[platform] = finding.Replacement;
                    string pattern = (string)field[platform]!;
                    string? label = (string?)reference[finding.Name]?["signatures"]?[platform];
                    var hits = Matches(binary, pattern);
                    if (finding.Status != "review" && hits.Length != 1) throw new InvalidDataException($"Not unique: {finding.Name}");
                    int[] truth = label == null ? [] : pattern == label ? hits : Matches(binary, label);
                    if (finding.Name == "IGameSystem_InitAllSystems_pFirst" &&
                        (finding.Evidence == null || finding.Status == "review" || truth.Length != 1 || !hits.SequenceEqual(truth)))
                        throw new InvalidDataException($"Unverified game system pointer for {target} {platform}.");
                    foreach (var candidate in finding.Candidates.Where(c => c.VerifiedPattern != null))
                    {
                        int match = Matches(binary, candidate.VerifiedPattern!).Single();
                        if (hits.Length == 1 ? hits[0] != match : truth.Length == 1 && truth[0] != match)
                            throw new InvalidDataException($"Conflicting model candidate for {finding.Name}.");
                    }
                    Check("signatures", finding.Name, finding.Status, finding.Reason, string.Join(' ', hits.Select(h => $"0x{h:x}")),
                          string.Join(' ', truth.Select(h => $"0x{h:x}")), truth.Length == 1);
                }
                foreach (var slot in report.Slots)
                {
                    var field = expected[slot.Name]!["offsets"]!;
                    if (slot.Status == "proposed") field[platform] = slot.Candidate;
                    string? label = reference[slot.Name]?["offsets"]?[platform]?.ToString();
                    Check("offsets", slot.Name, slot.Status, slot.Reason, field[platform]!.ToString(), label, label != null);
                }
                if (!JsonNode.DeepEquals(data, expected)) throw new InvalidDataException("Unexpected gamedata changes.");
                if (target == "27215354" && platform == "windows" &&
                    report.Findings.Single(f => f.Name == "CCSNavArea_IsValidNavMesh").Evidence is not { GlobalRva: "0x2335448", Slot: 33 })
                    throw new InvalidDataException("Navmesh reference differs from CS2_VibeSignatures 14201b.");
            }
        foreach (var (key, count) in counts.OrderBy(kv => kv.Key)) Console.WriteLine($"{key} {count}");
        if (counts.GetValueOrDefault(("offsets", "proposed", "agree")) < 50 ||
            counts.GetValueOrDefault(("offsets", "unchanged", "agree")) < 74 ||
            counts.GetValueOrDefault(("signatures", "proposed", "agree")) < 42)
            throw new InvalidDataException("Historical repair coverage regressed.");

        var proposal = JsonNode.Parse(File.ReadAllText(Path.Combine(output, "26879581-windows/gamedata.proposed.json")))!;
        foreach (var build in Revisions.Keys)
        {
            var binary = File.ReadAllBytes($"servers/{build}/server.dll");
            int Pointer(int p) => p + 8 + BinaryPrimitives.ReadInt32LittleEndian(binary.AsSpan(p + 3));
            Matches(binary, (string)proposal["CBasePlayerPawn_RemovePlayerItem"]!["signatures"]!["windows"]!).Single();
            int hit = Matches(binary, (string)proposal["CCSNavArea_IsValidNavMesh"]!["signatures"]!["windows"]!).Single();
            Matches(binary, "48 83 3D ? ? ? ? 00 0F 95 C0 C3").Single(p => Pointer(p) == Pointer(hit));
        }
        Console.WriteLine($"Both Windows repairs unique and navmesh pointer confirmed across {Revisions.Count} builds.");
    }
}
