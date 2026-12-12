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
    public void GhidraAttachesSiteErrorsEvenWhenNoSiteHasLines()
    {
        var path = Path.Combine(tmp.FullName, "context.json");
        File.WriteAllText(path, """{"0x10":{"error":"No function could be reconstructed"}}""");
        var example = Example();
        Ghidra.AttachOutput(path, "server", "", example.Before);
        var context = Assert.Single(example.Before).Context;
        Assert.Equal("No function could be reconstructed", context!.Error);
        Assert.Null(context.Lines);
        Assert.Contains("pseudo-C unavailable", new Review("1", "2", [example]).Markdown());
    }

    [Fact]
    public void GhidraRequiresAnOutputFileAndOneResultPerDistinctAddress()
    {
        var path = Path.Combine(tmp.FullName, "context.json");
        Site[] sites = [new("0x10"), new("0x10")];
        void Attach() => Ghidra.AttachOutput(path, "server", "log", sites);
        Assert.Contains("Ghidra failed", Assert.Throws<InvalidDataException>(Attach).Message);
        File.WriteAllText(path, "{}");
        Assert.Throws<InvalidDataException>(Attach);
        File.WriteAllText(path, """{"0x20":{"error":"missing"}}""");
        Assert.Contains("0x10", Assert.Throws<InvalidDataException>(Attach).Message);
        var context = new Context(["return;"], 0, "Function entry", null);
        var contexts = Ghidra.Contexts(new Dictionary<string, Context> { ["0x10"] = context }, sites);
        Assert.Equal([context, context], contexts);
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
        var merged = entry.Merge(baseline, current, RepairTests.Image());
        Assert.Equal(status, merged.Status);
        Assert.Equal(status != "review", merged.CanAdvance());
        Assert.Equal(result, (int)current["Clear"]!["offsets"]!["linux"]!);
        Assert.Equal(19, (int)current["Clear"]!["offsets"]!["windows"]!);
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(9, false)]
    [InlineData(10, false)]
    public void ManualSlotMustMatchATrustedCandidate(int slot, bool advance)
    {
        var pinned = JsonNode.Parse("""{"Clear":{"offsets":{"linux":6}}}""")!.AsObject();
        var current = pinned.DeepClone().AsObject();
        current["Clear"]!["offsets"]!["linux"] = slot;
        var entry = new Entry("Clear", "linux", "Vtable", "review", "weak or ambiguous slot",
            [new("0x10", Slot: 6)], [new("0x20", 0.8, 7, 2, true), new("0x30", 1, 8, 2), new("0x40", 1, 9, 1)]);
        var merged = entry.Merge(pinned, current, RepairTests.Image());
        Assert.Equal(advance ? "manual" : "review", merged.Status);
        Assert.Equal(advance, new Review("123", "124", [merged]).Advance);
        Assert.Equal(slot, (int)current["Clear"]!["offsets"]!["linux"]!);
    }

    [Fact]
    public void UnchangedPinnedSlotStillChecksTheRepositoryAfterAPartialUpdate()
    {
        var pinned = JsonNode.Parse("""{"Clear":{"offsets":{"linux":6}}}""")!.AsObject();
        var current = JsonNode.Parse("""{"Clear":{"offsets":{"linux":7}}}""")!.AsObject();
        var report = new Analysis("linux", "old", "new", [],
            [new("Clear", "Cache", "unchanged", 6, 6, 1, 6, null, "0x10", [new(6, "0x20", 1, 6, false)])]);

        var entry = Assert.Single(report.Cases()).Merge(pinned, current, RepairTests.Image());

        Assert.Equal("review", entry.Status);
        Assert.False(entry.CanAdvance());
        Assert.Equal(7, (int)current["Clear"]!["offsets"]!["linux"]!);
    }

    [Theory]
    [InlineData("33 44", null)]
    [InlineData("55 66", "0 times")]
    [InlineData("11 22", "2 times")]
    [InlineData("99 00", "outside")]
    [InlineData("??", "invalid")]
    public void ManualSignatureNeedsOneHitInCodeAcrossTheWholeImage(string pattern, string? failure)
    {
        var pinned = JsonNode.Parse("""{"Read":{"signatures":{"library":"server","linux":"AA BB"}}}""")!.AsObject();
        var current = pinned.DeepClone().AsObject();
        current["Read"]!["signatures"]!["linux"] = pattern;
        var server = RepairTests.Image([0x11, 0x22, 0x33, 0x44]);
        var target = server with { CodeOffset = 4, Image = [0x99, 0x00, 0x11, 0x22, .. server.Code] };
        var entry = Example().Merge(pinned, current, target);
        var review = new Review("123", "124", [entry]);
        Assert.Equal(pattern, (string)current["Read"]!["signatures"]!["linux"]!);
        Assert.Equal(failure == null, review.Advance);
        if (failure == null)
        {
            string page = review.Markdown();
            Assert.Equal("manual", entry.Status);
            Assert.Contains("Manual edits", page);
            Assert.Contains("`Read` · RVA `0x1002`", page);
            Assert.DoesNotContain("after comparing ambiguous candidates", page);
        }
        else
        {
            Assert.Equal("review", entry.Status);
            Assert.Contains(failure, entry.Reason);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Read":{"signatures":{"library":"server","windows":"11"}}}""")]
    public void RemovedValuesDropOutOfReview(string json)
    {
        var pinned = JsonNode.Parse("""{"Read":{"signatures":{"library":"server","linux":"11"}}}""")!.AsObject();
        var current = JsonNode.Parse(json)!.AsObject();
        var entry = Example().Merge(pinned, current, RepairTests.Image());
        Assert.Equal("unchanged", entry.Status);
        Assert.True(entry.CanAdvance());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), current));
    }

    [Theory]
    [InlineData("""{"library":"server","linux":"33 44"}""", "unchanged")]
    [InlineData("""{"library":"engine","linux":"33 44"}""", "review")]
    [InlineData("""{"linux":"33 44"}""", "review")]
    [InlineData("""{"library":"engine","linux":"11"}""", "review")]
    public void OnlyTheServerLibraryCanAcceptAServerProposal(string signature, string expected)
    {
        var pinned = JsonNode.Parse("""{"Read":{"signatures":{"library":"server","linux":"11"}}}""")!.AsObject();
        var current = pinned.DeepClone().AsObject();
        current["Read"]!["signatures"] = JsonNode.Parse(signature);
        var proposal = Example() with { Status = "proposed", Reason = null, Replacement = "33 44" };

        var merged = proposal.Merge(pinned, current, RepairTests.Image([0x33, 0x44]));

        Assert.Equal(expected, merged.Status);
        Assert.Equal(expected == "unchanged", merged.CanAdvance());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(signature), current["Read"]!["signatures"]));
        if (expected == "review")
        {
            Assert.Contains("library", merged.Reason);
            Assert.Null(merged.Replacement);
        }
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
        var pinned = JsonNode.Parse("""{"Read":{"signatures":{"library":"server","linux":"11"}}}""")!.AsObject();
        var current = pinned.DeepClone().AsObject();
        current["Read"]!["signatures"]!["linux"] = "22";
        report.Entries.Add(signature.Merge(pinned, current, RepairTests.Image([0x11])));
        Assert.False(report.Advance);
        Assert.Contains("Keeping baseline", report.Markdown());
        Assert.True(new Review("123", "124", []).Advance);
    }

    [Fact]
    public void DiffShowsChangesAndKeepsContextWithoutInventingMissingCode()
    {
        var example = Example();
        string page = new Review("123", "124", [example]).Markdown().ReplaceLineEndings("\n");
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
    public void BinDiffSuggestionsRemainVisibleWhenExcerptsExceedThePrBudget()
    {
        var context = new Context(Enumerable.Repeat(new string('x', 180), 12).ToArray(), 0, "Function entry", null);
        var large = Example() with { Status = "proposed", After = [new("0x30") { Context = context }] };
        var pending = Example() with { Name = "Read|Last", After = [new("0x40", BinDiff: new(0.8, 0.91))] };
        var review = new Review("1", "2", [.. Enumerable.Repeat(large, 32), pending]);
        string page = review.Markdown();
        Assert.Contains("Further excerpts omitted", page);
        Assert.Contains("Read&#124;Last` | weak or ambiguous match | `0x40` (confidence 0.910)", page.Split("## Review")[0]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(page) < 65536);
    }

    [Fact]
    public async Task StructuralEvidenceReachesTheModelButCannotGrantEligibility()
    {
        var entry = Example();
        var annotated = BinDiff.Annotate(entry, RepairTests.Image(), RepairTests.Image(), new(),
            new Dictionary<int, BinDiff.Match> { [0x10] = new(0x10, 0x40, 0.98, 0.95) });
        Assert.Equal(["0x20", "0x30", "0x40"], annotated.After.Select(s => s.Rva));
        Assert.Null(annotated.After[2].VerifiedPattern);
        var stub = new Stub { Choice = "C" };
        await Resolve(annotated, stub);
        Assert.Null(stub.Body);

        annotated.After[2].Context = entry.Before[0].Context;
        var result = await Resolve(annotated, stub);
        var input = JsonNode.Parse((string)JsonNode.Parse(stub.Body!)!["input"]!)!;
        Assert.Equal(["B"], input["eligible"]!.AsArray().Select(x => (string)x!));
        var extra = input["sites"]![3]!;
        Assert.Equal("C", (string)extra["candidate"]!);
        Assert.Equal(0.95, (double)extra["BinDiff"]!["Confidence"]!);
        Assert.Contains("return 7", (string)extra["pseudo_c"]!);
        Assert.Equal("review", result.Item.Status);
        Assert.Contains("BinDiff similarity 0.980, confidence 0.950", result.Page);
        Assert.Contains("review only", result.Page);
        Assert.Contains("\"linux\":\"11\"", result.Proposal);

        var corroborated = BinDiff.Annotate(entry, RepairTests.Image(), RepairTests.Image(), new(),
            new Dictionary<int, BinDiff.Match> { [0x10] = new(0x10, 0x30, 0.92, 0.99) });
        Assert.Equal(2, corroborated.After.Length);
        result = await Resolve(corroborated, new Stub());
        Assert.Equal("proposed", result.Item.Status);
        Assert.Equal("33 44", result.Item.Replacement);
        Assert.Contains("BinDiff similarity 0.920", result.Page);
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
        foreach (var blocked in new[] { item with { Reason = "repository value matches the target 0 times" },
            item with { Reason = "existing match remains plausible" }, item with { Truncated = true },
            item with { After = [item.After[0]] }, item with { Before = [] }, item with { Before = [new("0x10")] } })
        {
            stub = new Stub();
            Assert.Equal("review", (await Resolve(blocked, stub)).Item.Status);
            Assert.Null(stub.Body);
        }
    }
}
