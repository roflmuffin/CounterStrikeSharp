using System.Diagnostics;
using System.Security.Cryptography;

namespace SignatureLab;

internal static class Tool
{
    public static string Run(string exe, string cwd, int seconds, params string[] args)
    {
        var start = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true };
        start.Environment.Remove("OPENAI_API_KEY");
        string jdk = Path.GetFullPath(".ghidra/jdk/Contents/Home");
        if (exe.EndsWith("analyzeHeadless") && Directory.Exists(jdk))
        {
            start.Environment["JAVA_HOME"] = jdk;
            start.Environment["PATH"] = Path.Combine(jdk, "bin") + Path.PathSeparator + start.Environment["PATH"];
        }
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {exe}.");
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(seconds * 1000))
        {
            process.Kill(true);
            throw new TimeoutException($"{exe} timed out.");
        }
        string text = output.GetAwaiter().GetResult();
        if (process.ExitCode != 0 && !(exe == "git" && process.ExitCode == 1))
            throw new IOException($"{exe} failed ({process.ExitCode})\n{text[Math.Max(0, text.Length - 2000)..]}");
        return text;
    }
}

internal record Manifest(string Build, string Branch, string Depot, string Id, string Sha1)
{
    private const string Header = "build,branch,depot,manifest,sha1";
    private static readonly Dictionary<string, string> Files = new()
    {
        ["2347771"] = "game/csgo/bin/win64/server.dll",
        ["2347773"] = "game/csgo/bin/linuxsteamrt64/libserver.so"
    };
    private static readonly string Downloader = Environment.GetEnvironmentVariable("DEPOT_DOWNLOADER") ??
        (File.Exists(".depotdownloader/DepotDownloader") ? Path.GetFullPath(".depotdownloader/DepotDownloader") : "DepotDownloader");

    private static Manifest[] Pair(IEnumerable<Manifest> manifests)
    {
        var rows = manifests.OrderBy(row => row.Depot).ToArray();
        if (!rows.Select(r => r.Depot).SequenceEqual(Files.Keys) ||
            rows.Select(r => (r.Build, r.Branch)).Distinct().Count() != 1 ||
            rows.Any(r => r.Build.Length == 0 || !r.Build.All(char.IsAsciiDigit) ||
                          r.Id.Length == 0 || !r.Id.All(char.IsAsciiDigit) ||
                          r.Branch.Length == 0 || r.Branch.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.') ||
                          r.Sha1.Length != 40 || !r.Sha1.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Expected both server depots from one build with valid manifest IDs and checksums.");
        return rows;
    }

    public static IEnumerable<Manifest[]> Read(string file)
    {
        var lines = File.ReadAllLines(file);
        if (lines.Length < 2 || lines[0] != Header) throw new InvalidDataException($"Invalid manifest file {file}.");
        return lines.Skip(1).Select(line => line.Split(',') is [var build, var branch, var depot, var id, var sha]
            ? new Manifest(build, branch, depot, id, sha) : throw new InvalidDataException("Invalid manifest row."))
            .GroupBy(row => row.Build).Select(Pair);
    }

    public static void Write(string file, Manifest[] pair)
    {
        var rows = Pair(pair).Select(r => $"{r.Build},{r.Branch},{r.Depot},{r.Id},{r.Sha1}");
        File.WriteAllText(file, Header + "\n" + string.Join('\n', rows) + "\n");
    }

    public static Manifest[] PublicBuild()
    {
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            Tool.Run(Downloader, tmp.FullName, 180, "-app", "730", "-depot", "2347771", "2347773", "-manifest-only");
            return ParsePublic(Path.Combine(tmp.FullName, "depots"));
        }
        finally { tmp.Delete(true); }
    }

    public static Manifest[] ParsePublic(string depots)
    {
        return Pair(Files.Select(kv =>
        {
            var file = new DirectoryInfo(Path.Combine(depots, kv.Key))
                .GetFiles($"manifest_{kv.Key}_*.txt", SearchOption.AllDirectories).Single();
            string line = File.ReadLines(file.FullName).Single(l => l.Replace('\\', '/').EndsWith(" " + kv.Value, StringComparison.Ordinal));
            string sha = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[2];
            return new Manifest(file.Directory!.Name, "public", kv.Key, Path.GetFileNameWithoutExtension(file.Name).Split('_').Last(), sha);
        }));
    }

    public string Download(string root = "servers")
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, Build));
        string path = Path.Combine(dir.FullName, Path.GetFileName(Files[Depot]));
        if (!File.Exists(path))
        {
            var work = dir.CreateSubdirectory(Path.GetRandomFileName());
            try
            {
                File.WriteAllText(Path.Combine(work.FullName, "files.txt"), Files[Depot] + "\n");
                Tool.Run(Downloader, work.FullName, 180, "-app", "730", "-depot", Depot, "-branch", Branch, "-manifest", Id,
                         "-filelist", "files.txt", "-dir", "download", "-validate");
                string source = Path.Combine(work.FullName, "download", Files[Depot]);
                Verify(source);
                File.Move(source, path);
            }
            finally { work.Delete(true); }
        }
        else Verify(path);
        Console.WriteLine($"Verified {Build}/{Path.GetFileName(path)}");
        return path;
    }

    private void Verify(string path)
    {
        using var stream = File.OpenRead(path);
        if (!Convert.ToHexString(SHA1.HashData(stream)).Equals(Sha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Checksum mismatch for {path}.");
    }
}
