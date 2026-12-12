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
            AttachOutput(output, binary, log, sites);
        }
        finally { tmp.Delete(true); }
    }

    internal static void AttachOutput(string output, string binary, string log, Site[] sites)
    {
        if (!File.Exists(output)) throw new InvalidDataException($"Ghidra failed for {binary}\n{log[Math.Max(0, log.Length - 2000)..]}");
        var result = JsonSerializer.Deserialize<Dictionary<string, Context>>(File.ReadAllText(output), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException($"Missing Ghidra context for {binary}.");
        var contexts = Contexts(result, sites);
        foreach (var (rva, context) in result)
            if (context.Error != null) Console.WriteLine($"Ghidra {binary} at {rva} failed: {context.Error}");
        for (int i = 0; i < sites.Length; i++) sites[i].Context = contexts[i];
    }

    internal static Context[] Contexts(IReadOnlyDictionary<string, Context> result, Site[] sites)
    {
        if (result.Count != sites.Select(s => s.Rva).Distinct().Count())
            throw new InvalidDataException("Ghidra result count does not match requested sites.");
        return sites.Select(s => result.TryGetValue(s.Rva, out var context) && context != null
            ? context : throw new InvalidDataException($"Missing Ghidra context for {s.Rva}.")).ToArray();
    }
}
