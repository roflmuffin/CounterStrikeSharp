using System.Text.Json;
using Xunit;

namespace SignatureLab.Tests;

public class BinDiffTests
{
    private static readonly Server Old = new("linux", new string('a', 64), 0x1000, new byte[80], [0, 16, 32, 48, 64]);
    private static readonly Server Updated = new("linux", new string('b', 64), 0x2000, new byte[96], [0, 16, 32, 48, 64, 80]);

    [Fact]
    public void DatabaseMustMatchBothInputsAndContainOneToOneFunctionMatches()
    {
        const string row = """{"Source":4096,"Target":8208,"Similarity":0.8,"Confidence":0.91}""";
        string hashes = $"{Old.Sha256}\r\n{Updated.Sha256}\r\n";
        var valid = BinDiff.Parse(hashes, $"[{row}]", Old, Updated, [4096]);
        Assert.Equal(new BinDiff.Match(4096, 8208, 0.8, 0.91), valid[4096]);
        Assert.Empty(BinDiff.Parse(hashes, "", Old, Updated, [4096]));
        Assert.Throws<InvalidDataException>(() => BinDiff.Parse(hashes, $"[{row}]", Updated, Old, [4096]));
        Assert.Throws<JsonException>(() => BinDiff.Parse(hashes, "[{}]", Old, Updated, [4096]));
        foreach (string invalid in new[] {
            row.Replace("4096", "4128"), row.Replace("4096", "4097"), row.Replace("8208", "8209"),
            row.Replace("0.8", "1.1"), row.Replace("0.91", "-0.1"),
            row + "," + row.Replace("4096", "4112"), row + "," + row.Replace("8208", "8192")
        })
            Assert.Throws<InvalidDataException>(() => BinDiff.Parse(hashes, $"[{invalid}]", Old, Updated, [4096, 4097, 4112]));
    }

    [Theory]
    [InlineData("agree", 1)]
    [InlineData("conflict", null)]
    [InlineData("low confidence", null)]
    [InlineData("duplicate source", null)]
    [InlineData("duplicate target", null)]
    [InlineData("missing left", null)]
    public void BothVtableNeighborsMustIndependentlySupportTheSameShift(string scenario, int? expected)
    {
        var hints = new Hints { VTables = { ["Clear"] = "Cache" } };
        var old = RepairTests.Image();
        var updated = RepairTests.Image() with { Rva = 0x2000 };
        old.Tables["Cache"] = [0, 16, 32, 48, 64];
        updated.Tables["Cache"] = [0, 16, 32, 48, 64, 80];
        var matches = new Dictionary<int, BinDiff.Match>
        {
            [0x1010] = new(0x1010, 0x2020, 0.8, 0.90),
            [0x1020] = new(0x1020, 0x2030, 0.7, 0.85),
            [0x1030] = new(0x1030, 0x2040, 0.84, 0.99)
        };
        switch (scenario)
        {
            case "conflict": matches[0x1030] = matches[0x1030] with { Target = 0x2050 }; break;
            case "low confidence": matches[0x1010] = matches[0x1010] with { Confidence = 0.89 }; break;
            case "duplicate source": old.Tables["Cache"][0] = 16; break;
            case "duplicate target": updated.Tables["Cache"][0] = 32; break;
            case "missing left": matches.Remove(0x1010); break;
        }
        var entry = new Entry("Clear", "linux", "Vtable", "review", "weak or ambiguous slot",
                              [new("0x1020", Slot: 2)], [new("0x2030", 0.8, 3, 2, true)]);
        var result = BinDiff.Annotate(entry, old, updated, hints, matches);
        var site = Assert.Single(result.After);
        Assert.Equal(new BinDiffEvidence(0.7, 0.85, expected), site.BinDiff);
        Assert.True(site.Verified);
        Assert.Equal(entry.CanAdvance(), result.CanAdvance());
        Assert.Null(entry.After[0].BinDiff);
    }

    [Fact]
    public void NeverMoveADuplicateOrAcceptAMatchOutsideTheTargetClass()
    {
        var hints = new Hints { VTables = { ["Clear"] = "Cache" } };
        var old = RepairTests.Image();
        var updated = RepairTests.Image();
        old.Tables["Cache"] = [0, 16, 32];
        updated.Tables["Cache"] = [0, 32, 32, 48];
        var entry = new Entry("Clear", "linux", "Vtable", "review", "duplicate method body",
                              [new("0x1010", Slot: 1)], [new("0x1020", 1, 1, 1)]);
        foreach (int target in new[] { 0x1020, 0x1040, 0x1030 })
        {
            var result = BinDiff.Annotate(entry, old, updated, hints,
                new Dictionary<int, BinDiff.Match> { [0x1010] = new(0x1010, target, 1, 1) });
            Assert.Equal(target == 0x1030 ? 2 : 1, result.After.Length);
            Assert.Null(result.After[0].BinDiff);
            Assert.DoesNotContain(result.After, s => s.Verified);
            Assert.False(result.CanAdvance());
        }
    }

    [Fact]
    public void SkipIdenticalBinariesAndCrossPlatformPairsBeforeExport()
    {
        var original = RepairTests.Image() with { Sha256 = Old.Sha256, Entries = [123] };
        var entry = new Entry("Read", "linux", "Signature", "review", "weak or ambiguous match", [new("0x1000")], []);
        Entry[] entries = [entry];
        BinDiff.Attach(original, original, new(), entries, "unused");
        BinDiff.Attach(original, Updated with { Platform = "windows" }, new(), entries, "unused");
        Assert.Same(entry, entries[0]);
    }

    [Fact]
    public void MissingToolPreservesLocalChoices()
    {
        var original = RepairTests.Image([0x55, 0x5d, 0xc3]) with { Sha256 = Old.Sha256 };
        var target = RepairTests.Image([0x53, 0x5b, 0xc3]) with { Sha256 = Updated.Sha256 };
        var entry = new Entry("Read", "linux", "Signature", "review", "weak or ambiguous match",
                              [new("0x1000")], [new("0x1000", VerifiedPattern: "53 5B C3")]);
        Entry[] entries = [entry];
        BinDiff.Attach(original, target, new(), entries, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        Assert.Same(entry, entries[0]);
    }

    [Fact]
    public void ConfiguredCliMatchesAFunctionAcrossExportsWithoutChangingResolvedEntries()
    {
        byte[] body = Convert.FromHexString("554889E54883EC204889FB4885FF74034889D85BC9C3");
        byte[] other = Convert.FromHexString("B80100000083C00283E00131D2C3");
        var original = RepairTests.Image(body, other) with { Sha256 = Old.Sha256 };
        var target = RepairTests.Image(other, body) with { Sha256 = Updated.Sha256 };
        var entry = new Entry("Read", "linux", "Signature", "review", "weak or ambiguous match", [new("0x1000")], []);
        Entry[] entries = [entry, entry with { Status = "proposed" }, entry with { Truncated = true },
            entry with { Status = "manual" }, entry with { Reason = "repository value matches the target 0 times" },
            entry with { Before = [new("0x1000", Interior: true)] }];
        var executable = Environment.GetEnvironmentVariable("BINDIFF");
        BinDiff.Attach(original, target, new(), entries, executable);
        Assert.All(entries.Skip(1), item => Assert.Empty(item.After));
        if (string.IsNullOrWhiteSpace(executable)) Assert.Same(entry, entries[0]);
        else
        {
            var site = Assert.Single(entries[0].After);
            Assert.Equal(target.Address(target.Entries[1]), site.Rva);
            Assert.NotNull(site.BinDiff);
            Assert.Null(site.VerifiedPattern);
            Assert.False(entries[0].CanAdvance());
        }
    }
}
