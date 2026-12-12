using System.Security.Cryptography;
using System.Text.Json;

namespace SignatureLab;

internal record Context(string[]? Lines, int Focus, string? Mapping, string? Instruction, string? Error = null);

internal static class Ghidra
{
    public static void Attach(string binary, string digest, Site[] sites)
    {
        using (var file = File.OpenRead(binary))
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != digest)
                throw new InvalidDataException($"Binary does not match report {binary}.");
        string? home = Environment.GetEnvironmentVariable("GHIDRA_HOME");
        string exe = Path.GetFullPath(Path.Combine(home ?? ".ghidra/ghidra_12.2_PUBLIC", "support/analyzeHeadless"));
        if (sites.Length == 0 || home == null && !File.Exists(exe)) return;
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(tmp.FullName, "sites.txt");
            string output = Path.Combine(tmp.FullName, "context.json");
            var requests = sites.GroupBy(s => s.Rva).ToArray();
            File.WriteAllLines(input, requests.Select(g => g.Key + (g.Any(s => s.Interior) ? " interior" : "")));
            Console.WriteLine($"Decompiling {requests.Length} sites in {binary}");
            string log = Tool.Run(exe, tmp.FullName, 600, tmp.FullName, "Review", "-import", Path.GetFullPath(binary),
                                  "-noanalysis", "-deleteProject", "-scriptPath", Path.GetFullPath("ghidra"),
                                  "-postScript", "ReviewContext.java", input, output);
            if (!File.Exists(output)) throw new InvalidDataException($"Ghidra failed for {binary}\n{log[Math.Max(0, log.Length - 2000)..]}");
            var result = JsonSerializer.Deserialize<Dictionary<string, Context>>(File.ReadAllText(output), JsonSerializerOptions.Web);
            if (result == null || result.Count != requests.Length || !result.Values.Any(c => c.Lines is { Length: > 0 }))
                throw new InvalidDataException($"Missing Ghidra context for {binary}.");
            foreach (var site in sites) site.Context = result[site.Rva];
        }
        finally { tmp.Delete(true); }
    }
}
