using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace SignatureLab.Tests;

public class WorkflowTests : IDisposable
{
    private readonly DirectoryInfo tmp = Directory.CreateTempSubdirectory();
    public void Dispose() => tmp.Delete(true);

    private static readonly Manifest Windows = new("123", "public", "2347771", "456", new string('a', 40));
    private static readonly Manifest Linux = new("123", "public", "2347773", "789", new string('b', 40));

    [Fact]
    public void PublicPairRoundTripsAsNextBaseline()
    {
        foreach (var (row, name) in new[] { (Windows, @"win64\server.dll"), (Linux, "linuxsteamrt64/libserver.so") })
        {
            var dir = tmp.CreateSubdirectory($"{row.Depot}/{row.Build}");
            File.WriteAllText(Path.Combine(dir.FullName, $"manifest_{row.Depot}_{row.Id}.txt"),
                              $"100 1 {row.Sha1} 0 game/csgo/bin/{name}\n");
        }
        var pair = Manifest.ParsePublic(tmp.FullName);
        string path = Path.Combine(tmp.FullName, "baseline.csv");
        Manifest.Write(path, pair);
        Assert.Equal([Windows, Linux], Manifest.Read(path).Single());
        Assert.DoesNotContain('\r', File.ReadAllText(path));
        Directory.Move(Path.Combine(tmp.FullName, Linux.Depot, "123"), Path.Combine(tmp.FullName, Linux.Depot, "124"));
        Assert.Throws<InvalidDataException>(() => Manifest.ParsePublic(tmp.FullName));
    }

    [Fact]
    public void RejectMissingDuplicateMixedOrMalformedManifestRows()
    {
        foreach (Manifest[] pair in new Manifest[][] {
            [Windows], [Windows, Windows], [Windows, Linux with { Branch = "other" }],
            [Windows, Linux with { Id = "invalid" }], [Windows, Linux with { Sha1 = "bad" }],
            [Windows with { Build = "../123" }, Linux with { Build = "../123" }]
        })
            Assert.Throws<InvalidDataException>(() => Manifest.Write(Path.Combine(tmp.FullName, "bad.csv"), pair));
    }

    [Fact]
    public void RejectIncorrectInputBeforeUsingTheCacheOrRunningGhidra()
    {
        var dir = tmp.CreateSubdirectory("123");
        var path = Path.Combine(dir.FullName, "server.dll");
        File.WriteAllText(path, "bad");
        Assert.Throws<InvalidDataException>(() => Windows.Download(tmp.FullName));
        Assert.Throws<InvalidDataException>(() => Ghidra.Attach(path, "wrong", [new("0x1000")]));
        Assert.Equal("bad", File.ReadAllText(path));
    }

    [Fact]
    public void KeepDuplicateSlotsAndIncludeUnrankedPatternHits()
    {
        var report = new Analysis("windows", "old", "new",
            [new("Read", "review", ["0x10"], ["0x20", "0x30"], [new("0x20", 0.6)])],
            [new("Clear", "Cache", "review", 4, 5, 1, 0, "duplicate method body", "0x50",
                 [new(5, "0x60", 1, 0, false), new(8, "0x60", 1, 0, false)])]);
        var entries = report.Cases().ToArray();
        Assert.Equal(["0x20", "0x30"], entries[0].After.Select(s => s.Rva));
        Assert.All(entries[0].After, s => Assert.True(s.OriginalHit));
        Assert.Equal([5, 8], entries[1].After.Select(s => s.Slot!.Value));
        Assert.False(entries[1].CanAdvance());
    }

    [Theory]
    [InlineData(6, "proposed", 7)]
    [InlineData(7, "unchanged", 7)]
    [InlineData(8, "review", 8)]
    public void RepeatRunsPreserveManualChangesAndDoNotDoubleShift(int slot, string status, int result)
    {
        var baseline = JsonNode.Parse("""{"Clear":{"offsets":{"linux":6,"windows":19}}}""")!.AsObject();
        var current = baseline.DeepClone().AsObject();
        current["Clear"]!["offsets"]!["linux"] = slot;
        var entry = new Entry("Clear", "linux", "Vtable", "proposed", null, [new("0x10", Slot: 6)], [new("0x20", Slot: 7)]);
        var merged = entry.Merge(baseline, current);
        Assert.Equal(status, merged.Status);
        Assert.Equal(status != "review", merged.CanAdvance());
        Assert.Equal(result, (int)current["Clear"]!["offsets"]!["linux"]!);
        Assert.Equal(19, (int)current["Clear"]!["offsets"]!["windows"]!);
    }

    [Fact]
    public void BaselineAdvancesOnlyWhenUnresolvedEntriesStillMatch()
    {
        var slot = new Entry("Clear", "linux", "Vtable", "review", "duplicate method body",
                             [new("0x10", Slot: 6)], [new("0x20", 1, 6, 3)]);
        var hit = new Site("0x20", 1, OriginalHit: true);
        var signature = Example() with { After = [hit] };
        var report = new Review("123", "124", [slot, signature]);
        Assert.True(report.Advance);
        Assert.Contains("advances the baseline", report.Markdown());
        Assert.False((slot with { After = [new("0x20", 1, 7, 6)] }).CanAdvance());
        Assert.False((signature with { After = [hit, hit] }).CanAdvance());
        Assert.False((signature with { After = [] }).CanAdvance());
        Assert.False((signature with { After = [hit with { Score = 0.7 }] }).CanAdvance());
        report.Entries.Add(signature with { Reason = "repository value diverged from baseline" });
        Assert.False(report.Advance);
        Assert.Contains("Keeping baseline", report.Markdown());
        Assert.True(new Review("123", "124", []).Advance);
    }

    [Fact]
    public void DiffShowsChangesAndKeepsContextWithoutInventingMissingCode()
    {
        var example = Example();
        string page = new Review("123", "124", [example]).Markdown();
        Assert.Contains("```diff\n--- a/123/0x10.c\n+++ b/124/0x30.c\n@@ ", page);
        Assert.Contains("-return 7;  /* match */", page);
        Assert.Contains("+return 8;  /* match */", page);
        Assert.Contains("\n int read()", page);
        Assert.Contains("Identical excerpts.", page);
        var missing = example with { Before = [], Name = "</summary>@user`" };
        page = new Review("123", "124", [missing]).Markdown();
        Assert.DoesNotContain("```diff", page);
        Assert.DoesNotContain(missing.Name, page);
        Assert.Contains("No baseline address resolved", page);
        Assert.Contains("return 8;", page);
        var duplicate = example with { Before = [example.Before[0], example.Before[0]] };
        Assert.Contains("Multiple baseline matches", new Review("123", "124", [duplicate]).Markdown());
    }

    [Fact]
    public void ReplayScannerChecksOverlapsAndEndOfFile()
    {
        Assert.Equal([0, 1], Replay.Matches([1, 1, 1], "01 01"));
        Assert.Equal([2], Replay.Matches([0, 0, 1, 2, 3], "?? 02 03"));
    }

    private static Entry Example()
    {
        var context = new Context(["int read()", "return 7;"], 1, "Function entry", "MOV EAX,7");
        var source = new Site("0x10") { Context = context };
        return new("Read", "linux", "Signature", "review", "weak or ambiguous match", [source],
                   [source with { Rva = "0x20" }, new("0x30", VerifiedPattern: "33 44")
                       { Context = context with { Lines = ["int read()", "return 8;"] } }]);
    }

    private sealed class Stub : HttpMessageHandler
    {
        public string? Body;
        public string Choice = "B";
        public string? Raw;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Timeout;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.openai.com/v1/responses", request.RequestUri!.ToString());
            Assert.Equal("Bearer test-key", request.Headers.Authorization!.ToString());
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (Timeout) throw new TaskCanceledException();
            var text = JsonSerializer.Serialize(new { choice = Choice, evidence = "Returns eight." });
            var message = new { type = "message", content = new[] { new { type = "output_text", text } } };
            return new(Status) { Content = new StringContent(Raw ?? JsonSerializer.Serialize(new { status = "completed", output = new[] { message } })) };
        }
    }

    private async Task<(Entry Item, string Proposal, string Page)> Resolve(Entry item, Stub stub, string? key = "test-key")
    {
        string proposal = Path.Combine(tmp.FullName, "gamedata.proposed.json");
        File.WriteAllText(proposal, """{"Read":{"signatures":{"linux":"11","windows":"12"},"offsets":{"linux":7}}}""");
        new Review("1", "2", [item]).Save(tmp.FullName);
        using var client = new HttpClient(stub);
        await Decisions.Resolve(tmp.FullName, client, key);
        string document = File.ReadAllText(Path.Combine(tmp.FullName, "comparison.json"));
        Assert.DoesNotContain("test-key", document);
        var report = JsonSerializer.Deserialize<Review>(document, JsonSerializerOptions.Web)!;
        return (report.Entries.Single(), File.ReadAllText(proposal), File.ReadAllText(Path.Combine(tmp.FullName, "review.md")));
    }

    [Fact]
    public async Task OnlyVerifiedLocalCandidatesCanBeApplied()
    {
        var stub = new Stub();
        var result = await Resolve(Example(), stub);
        Assert.Equal("proposed", result.Item.Status);
        var request = JsonNode.Parse(stub.Body!)!;
        Assert.False((bool)request["store"]!);
        var choices = request["text"]!["format"]!["schema"]!["properties"]!["choice"]!["enum"]!.AsArray();
        Assert.Equal(["B", "abstain"], choices.Select(x => (string)x!));
        Assert.DoesNotContain("33 44", (string)request["input"]!);
        Assert.Contains("return 7", (string)request["input"]!);
        var signatures = JsonNode.Parse(result.Proposal)!["Read"]!["signatures"]!;
        Assert.Equal("33 44", (string)signatures["linux"]!);
        Assert.Equal("12", (string)signatures["windows"]!);
        Assert.Contains("`0x10` → `0x30`", result.Page);
        Assert.Contains("Candidate B (proposed)", result.Page);
        Assert.Contains("Returns eight.", result.Page);
        var slot = Example() with { Kind = "Vtable", Reason = "weak or ambiguous slot" };
        slot.Before[0] = slot.Before[0] with { Slot = 7 };
        slot.After[1] = slot.After[1] with { Verified = true, Slot = 9 };
        result = await Resolve(slot, new Stub());
        Assert.Equal(9, (int)JsonNode.Parse(result.Proposal)!["Read"]!["offsets"]!["linux"]!);
    }

    [Fact]
    public async Task InvalidResponseAbstentionAndFailuresKeepInput()
    {
        foreach (var stub in new Stub[] {
            new() { Choice = "A" }, new() { Choice = "Z" }, new() { Choice = "abstain" }, new() { Raw = "bad" },
            new() { Raw = """{"status":"incomplete"}""" },
            new() { Raw = """{"status":"completed","output":[{"type":"message","content":[{"type":"refusal"}]}]}""" },
            new() { Status = HttpStatusCode.TooManyRequests }, new() { Timeout = true }
        })
        {
            var result = await Resolve(Example(), stub);
            Assert.Equal("review", result.Item.Status);
            Assert.Contains("\"linux\":\"11\"", result.Proposal);
        }
    }

    [Fact]
    public async Task NoRequestWithoutKeyOrWhenLocalChecksFail()
    {
        var item = Example();
        var stub = new Stub();
        await Resolve(item, stub, null);
        Assert.Null(stub.Body);
        foreach (var blocked in new[] { item with { Reason = "repository value diverged from baseline" },
            item with { Reason = "existing match remains plausible" }, item with { Truncated = true },
            item with { After = [item.After[0]] }, item with { Before = [] }, item with { Before = [new("0x10")] } })
        {
            stub = new Stub();
            Assert.Equal("review", (await Resolve(blocked, stub)).Item.Status);
            Assert.Null(stub.Body);
        }
    }
}
