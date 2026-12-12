using System.Text.Json.Nodes;
using SignatureLab;

try
{
    switch (args)
    {
        case ["download"] or ["download", _]:
            var pairs = Manifest.Read("manifests.csv").Where(p => args.Length == 1 || p[0].Build == args[1]).ToArray();
            if (pairs.Length == 0) throw new InvalidDataException("Unknown build.");
            foreach (var row in pairs.SelectMany(pair => pair)) row.Download();
            return 0;
        case ["update", _] or ["update", _, _]:
            return Sync.Update(args[1], args.ElementAtOrDefault(2));
        case ["decide", var directory]:
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 131072 })
                await Decisions.Resolve(directory, client, Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
            return 0;
        case ["replay", var folder]:
            await Replay.Run(folder);
            return 0;
        case [_, _, _, _] or [_, _, _, _, _]:
            var data = JsonNode.Parse(File.ReadAllText(args[2]))!.AsObject();
            var hints = Hints.Read(args.ElementAtOrDefault(4) ?? Path.Combine(AppContext.BaseDirectory, "hints.json"));
            var (report, _, _) = Analysis.Run(args[0], args[1], data, hints, args[3]);
            foreach (var row in report.Findings)
            {
                string candidates = string.Join(" ", row.Candidates.Select(c => $"{c.Rva}:{c.Score:F3}"));
                Console.WriteLine($"{row.Status,-10} {row.Name,-40} {row.After.Length,2} {candidates} {row.Reason}");
            }
            foreach (var row in report.Slots)
                Console.WriteLine($"{row.Status,-10} {row.Name,-40} {row.Before} -> {row.Candidate} {row.Reason}");
            return report.Findings.Any(f => f.Status == "review") || report.Slots.Any(s => s.Status == "review") ? 1 : 0;
        default:
            Console.Error.WriteLine("""
                Usage: SignatureLab download [build] | update <output> [reference.json] | decide <output> | replay <output>
                       SignatureLab <old-server> <new-server> <old-gamedata.json> <new-output-directory> [hints.json]
                """);
            return 2;
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}
