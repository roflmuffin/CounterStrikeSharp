using System.Text.Json.Nodes;
using Xunit;

namespace SignatureLab.Tests;

public class RepairTests
{
    [Fact]
    public void ScanHandlesBothFormatsLiteralZeroOverlapsAndLastPosition()
    {
        byte[] code = [0, 0x2A, 1, 0, 0x2A, 0];
        Assert.Equal([0, 3], Pattern.Scan(code, "00 2A ?"));
        Assert.Equal([3], Pattern.Scan(code, @"\x00\x2A\x00"));
        Assert.Equal([2], Pattern.Scan(code, "?? 00 2A 00"));
        Assert.Equal([0, 1], Pattern.Scan([1, 1, 1], "01 01"));
        Assert.Empty(Pattern.Scan(code, "00 2A 01 00 2A 00 FF"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?? ?")]
    [InlineData("GH")]
    [InlineData("F")]
    [InlineData("01 0?")]
    [InlineData(@"\x55\xZ0")]
    public void InvalidPatternsAreRejected(string pattern) =>
        Assert.Throws<InvalidDataException>(() => Pattern.Scan([0], pattern));

    [Fact]
    public void GenerationMasksRelativeAddressesAndImmediates()
    {
        var code = Convert.FromHexString("554889E5488B05112233444883EC20E8443322114885C0C3");
        var pattern = Pattern.Generate(Image(code), 0);
        Assert.Equal("55 48 89 E5 48 8B 05 ? ? ? ? 48 83 EC ? E8 ? ? ? ? 48 85 C0", pattern);
        code[7]++;
        code[14]++;
        code[16]++;
        Assert.Equal([0], Pattern.Scan(code, pattern!));
    }

    [Fact]
    public void NeverExtendPastReturnToDistinguishClones()
    {
        var code = Convert.FromHexString("554889E54883EC104883C4105DC3CC");
        Assert.Null(Pattern.Generate(Image([.. code, 1, .. code, 2]), 0));
    }

    private static readonly byte[] Body = Convert.FromHexString("554889E54883EC204889FB4885FF74034889D85BC9C3");
    private static readonly byte[] Changed = Convert.FromHexString("554889E54883EC404889FB4885FF74034889D85BC9C3");
    private static readonly byte[] Other = Convert.FromHexString("B80100000083C00283E00131D2C3");

    private static JsonObject Data() => JsonNode.Parse("""
        {"Example":{"signatures":{"library":"server","linux":"55 48 89 E5 48 83 EC 20","windows":"11 22"}},
         "External":{"signatures":{"library":"engine","linux":"11"}},
         "Field":{"offsets":{"linux":42}}}
        """)!.AsObject();

    internal static Server Image(params byte[][] bodies)
    {
        var bytes = new List<byte>();
        var entries = new List<int>();
        foreach (var body in bodies)
        {
            entries.Add(bytes.Count);
            bytes.AddRange(body);
            bytes.Add(0xCC);
        }
        return new("linux", "", 0x1000, bytes.ToArray(), entries.ToArray());
    }

    [Fact]
    public void ReferenceFillsMissingEntriesFieldsAndPlatformsWithoutChangingEitherInput()
    {
        var pinned = Data();
        var current = Data();
        pinned["Example"]!["signatures"]!.AsObject().Remove("windows");
        current["Example"]!["signatures"]!["linux"] = "33 44";
        current["Example"]!["offsets"] = new JsonObject { ["linux"] = 3 };
        current["Field"]!["offsets"]!["linux"] = 1;
        current["Field"]!["offsets"]!["windows"] = 2;
        current["New"] = current["Example"]!.DeepClone();
        var reference = Sync.Reference(pinned, current);

        Assert.Equal("55 48 89 E5 48 83 EC 20", (string)reference["Example"]!["signatures"]!["linux"]!);
        Assert.Equal("11 22", (string)reference["Example"]!["signatures"]!["windows"]!);
        Assert.Equal(3, (int)reference["Example"]!["offsets"]!["linux"]!);
        Assert.Equal(42, (int)reference["Field"]!["offsets"]!["linux"]!);
        Assert.Equal(2, (int)reference["Field"]!["offsets"]!["windows"]!);
        Assert.True(JsonNode.DeepEquals(current["New"], reference["New"]));
        Assert.Null(pinned["New"]);
        Assert.Null(pinned["Example"]!["signatures"]!["windows"]);
        Assert.Equal("33 44", (string)current["Example"]!["signatures"]!["linux"]!);
    }

    [Fact]
    public void NewSignatureBrokenByTargetBlocksAdvance()
    {
        var current = Data();
        var reference = Sync.Reference(new JsonObject(), current);
        var target = Image(Other);
        var rows = Repair.Run(Image(Body), target, reference.DeepClone().AsObject());
        var analysis = new Analysis("linux", "old", "new", rows, []);
        var entry = Assert.Single(analysis.Cases()).Merge(reference, current, target);
        Assert.Equal("review", entry.Status);
        Assert.False(new Review("1", "2", [entry]).Advance);
        Assert.True(JsonNode.DeepEquals(Data(), current));
    }

    [Theory]
    [InlineData(0, "no baseline match", true)]
    [InlineData(2, "baseline not unique", false)]
    public void OnlyMissingBaselineMatchesCanUseTargetAlone(int count, string reason, bool advance)
    {
        var old = count == 0 ? Image(Other) : Image(Body, Body);
        var target = Image(Body);
        var rows = Repair.Run(old, target, Data());
        Assert.Equal(reason, Assert.Single(rows).Reason);
        var analysis = new Analysis("linux", "old", "new", rows, []);
        var entry = Assert.Single(analysis.Cases()).Merge(Data(), Data(), target);
        Assert.Equal(advance, new Review("1", "2", [entry]).Advance);
    }

    [Fact]
    public void AManualEditIsCheckedEvenWhenThePinnedSignatureIsUnchanged()
    {
        var target = Image(Body);
        var current = Data();
        current["Example"]!["signatures"]!["linux"] = "11 22";
        var rows = Repair.Run(target, target, Data());
        Assert.Equal("unchanged", Assert.Single(rows).Status);
        var analysis = new Analysis("linux", "old", "new", rows, []);
        var entry = Assert.Single(analysis.Cases()).Merge(Data(), current, target);
        Assert.False(entry.CanAdvance());
        Assert.Contains("0 times", entry.Reason);
    }

    [Fact]
    public void AProposedRepairCannotOverwriteAManualSignature()
    {
        var target = Image(Other, Changed);
        var current = Data();
        current["Example"]!["signatures"]!["linux"] = "48 83 EC 40";
        var rows = Repair.Run(Image(Body, Other), target, Data());
        Assert.Equal("proposed", Assert.Single(rows).Status);
        var analysis = new Analysis("linux", "old", "new", rows, []);
        var entry = Assert.Single(analysis.Cases()).Merge(Data(), current, target);
        Assert.Equal("manual", entry.Status);
        Assert.Null(entry.Replacement);
        Assert.Equal("48 83 EC 40", (string)current["Example"]!["signatures"]!["linux"]!);
    }

    [Fact]
    public void AnExtraHitOutsideCodeBlocksUnchangedAndUnresolvedSignatures()
    {
        var old = Image(Body);
        var target = old with { Image = [.. old.Code, .. Body] };
        foreach (var baseline in new[] { old, old with { Entries = [] }, Image(Other) })
        {
            var rows = Repair.Run(baseline, target, Data());
            var analysis = new Analysis("linux", "old", "new", rows, []);
            var entry = Assert.Single(analysis.Cases()).Merge(Data(), Data(), target);
            Assert.Equal("review", entry.Status);
            Assert.False(entry.CanAdvance());
        }
    }

    [Fact]
    public void ProposalsMustMatchExactlyOnceAtTheIntendedFileOffset()
    {
        var server = Image(Other, Changed);
        int position = server.Entries[1];
        var mapped = server with { Image = [0, 0, .. server.Code], CodeOffset = 2 };
        string pattern = Assert.IsType<string>(Pattern.Generate(mapped, position));
        var parsed = Pattern.Parse(pattern);
        Assert.True(Pattern.UniqueAt(mapped, position, parsed));
        Assert.False(Pattern.UniqueAt(mapped, 0, parsed));
        Assert.False(Pattern.UniqueAt(mapped, position, Pattern.Parse("DE AD BE EF")));

        var duplicate = mapped with { Image = [.. mapped.Image, .. Changed] };
        Assert.Single(Pattern.Scan(duplicate.Code, parsed));
        Assert.False(Pattern.UniqueAt(duplicate, position, parsed));
        var data = Data();
        var row = Assert.Single(Repair.Run(Image(Body, Other), duplicate, data));
        Assert.Equal("no unique masked prefix", row.Reason);
        Assert.Null(row.Replacement);
        Assert.True(JsonNode.DeepEquals(Data(), data));
    }

    [Fact]
    public void RelocatedFunctionRepairedWithoutChangingOtherData()
    {
        var data = Data();
        var updated = Image(Other, Changed);
        var result = Assert.Single(Repair.Run(Image(Body, Other), updated, data));
        Assert.Equal("proposed", result.Status);
        Assert.Empty(result.After);
        Assert.Equal([updated.Entries[1]], Pattern.Scan(updated.Code, result.Replacement!));
        var expected = Data();
        expected["Example"]!["signatures"]!["linux"] = result.Replacement;
        Assert.True(JsonNode.DeepEquals(expected, data));
        Assert.Equal("unchanged", Assert.Single(Repair.Run(updated, updated, data)).Status);
    }

    [Fact]
    public void UniqueDecoyDoesNotCountAsUnchanged()
    {
        var decoy = Convert.FromHexString("554889E54883EC2031C0C3");
        var row = Assert.Single(Repair.Run(Image(Body, Other), Image(decoy, Changed), Data()));
        Assert.Single(row.After);
        Assert.NotEqual(row.After[0], row.Candidates[0].Rva);
        Assert.NotEqual("unchanged", row.Status);
    }

    [Fact]
    public void AmbiguityOrMissingEvidencePreservesInput()
    {
        foreach (var (old, updated) in new[]
        {
            (Image(Body, Body), Image(Changed)),
            (Image(Other), Image(Changed)),
            (Image(Body), Image(Changed, Changed)),
            (Image(Body), Image(Other)),
            (Image(Body) with { Entries = [] }, Image(Changed)),
            (Image(Body, Changed), Image(Changed))
        })
        {
            var data = Data();
            var row = Assert.Single(Repair.Run(old, updated, data));
            Assert.Equal("review", row.Status);
            Assert.Null(row.Replacement);
            Assert.True(JsonNode.DeepEquals(Data(), data));
        }
    }

    private static Server GlobalImage(byte delta)
    {
        var body = Convert.FromHexString("488B05F91F0000488D15F20F00004885C0488B0DE81F0000C3");
        var accessor = Convert.FromHexString("488D0DDF1F0000C3");
        var server = Image(body, accessor, Other);
        foreach (var p in new[] { 3, 20, server.Entries[1] + 3 })
            server.Code[p] += delta;
        server.Constants.Add((0x2000, "Cache full\0"u8.ToArray()));
        server.Writable.Add((0x3000, 32));
        server.Tables["Cache"] = [server.Entries[2], server.Entries[1]];
        return server;
    }

    [Fact]
    public void GlobalHintDerivesTheOperandAndTracksAMovedAccessor()
    {
        var data = Data();
        data["Example"]!["signatures"]!["linux"] = "48 8B 05 00 00 00 00 C3";
        var old = GlobalImage(0);
        var updated = GlobalImage(4);
        Array.Reverse(updated.Tables["Cache"]);
        var hints = new Dictionary<string, GlobalHint> { ["Example"] = new("Cache full", "Cache") };
        Assert.Equal("review", Assert.Single(Repair.Run(old, updated, data)).Status);
        var proposal = Assert.Single(Repair.Run(old, updated, data, hints));
        Assert.Equal("proposed", proposal.Status);
        Assert.Equal(new GlobalEvidence("0x1000", "0x1000", "0x3004", "Cache full", "Cache", 0), proposal.Evidence);
        Assert.Equal([0], Pattern.Scan(updated.Code, proposal.Replacement!));
        Assert.Equal("unchanged", Assert.Single(Repair.Run(updated, updated, data, hints)).Status);
    }

    [Theory]
    [InlineData("label")]
    [InlineData("second reference")]
    [InlineData("missing table")]
    [InlineData("duplicate slot")]
    [InlineData("accessor")]
    [InlineData("writable range")]
    [InlineData("conflicting hit")]
    public void GlobalHintRefusesConflictingOrMissingEvidence(string failure)
    {
        var old = GlobalImage(0);
        var updated = GlobalImage(4);
        var data = Data();
        data["Example"]!["signatures"]!["linux"] = "48 8B 05 00 00 00 00 C3";
        switch (failure)
        {
            case "label": updated.Constants.Clear(); break;
            case "second reference": updated.Code[20]++; break;
            case "missing table": updated.Tables.Clear(); break;
            case "duplicate slot": updated.Tables["Cache"][0] = updated.Entries[1]; break;
            case "accessor": updated.Code[updated.Entries[1] + 3]++; break;
            case "writable range": updated.Writable[0] = (0x3004, 7); break;
            case "conflicting hit":
                Convert.FromHexString("488B0500000000C3").CopyTo(updated.Code, updated.Entries[2]);
                break;
        }
        var original = data.DeepClone();
        var hints = new Dictionary<string, GlobalHint> { ["Example"] = new("Cache full", "Cache") };
        var result = Assert.Single(Repair.Run(old, updated, data, hints));
        Assert.Equal("review", result.Status);
        Assert.Equal("target global evidence missing or ambiguous", result.Reason);
        Assert.True(JsonNode.DeepEquals(original, data));
    }

    [Fact]
    public void StringReferenceFindsTheSamePointerConsumerAfterRegisterChanges()
    {
        var old = PointerImage("48 8B 1D F2 1F 00 00 48 85 DB 74 06 48 8B 43 08 48 85 C0 C3");
        var updated = PointerImage("4C 8B 35 FA 1F 00 00 4D 85 F6 74 06 49 8B 46 08 48 85 C0 C3");
        var data = Data();
        data["Example"]!["signatures"]!["linux"] = "48 8B 1D ? ? ? ? 48 85 DB";
        var hints = new Dictionary<string, GlobalHint> { ["Example"] = new("Read cache", LoadAndTestAfterString: true) };
        var proposal = Assert.Single(Repair.Run(old, updated, data, hints));
        Assert.Equal("proposed", proposal.Status);
        Assert.Equal(new GlobalEvidence("0x1007", "0x1007", "0x3008", "Read cache", null, null), proposal.Evidence);
        Assert.Equal([7], Pattern.Scan(updated.Code, proposal.Replacement!));
        Assert.Equal("unchanged", Assert.Single(Repair.Run(updated, updated, data, hints)).Status);
    }

    private static Server PointerImage(string instructions)
    {
        var image = Image(Convert.FromHexString("488D0DF90F0000" + instructions.Replace(" ", "")));
        image.Constants.Add((0x2000, "Read cache\0"u8.ToArray()));
        image.Writable.Add((0x3000, 16));
        return image;
    }

    [Theory]
    [InlineData("unknown string")]
    [InlineData("wrong register")]
    [InlineData("read-only target")]
    [InlineData("unreachable")]
    [InlineData("ambiguous loads")]
    [InlineData("conflicting hit")]
    public void LoadAfterStringRequiresUniqueCorroboratingEvidence(string failure)
    {
        const string load = "48 8B 1D F2 1F 00 00 48 85 DB";
        var old = PointerImage(load + " C3");
        var updated = PointerImage(failure switch
        {
            "wrong register" => "48 8B 1D F2 1F 00 00 48 85 C0 C3",
            "unreachable" => "C3 48 8B 1D F1 1F 00 00 48 85 DB C3",
            "ambiguous loads" => load + " 48 8B 1D F0 1F 00 00 48 85 DB C3",
            "conflicting hit" => "4C 8B 35 F2 1F 00 00 4D 85 F6 C3 " + load,
            _ => load + " C3"
        });
        if (failure == "unknown string") updated.Constants.Clear();
        if (failure == "read-only target") updated.Writable.Clear();
        var data = Data();
        data["Example"]!["signatures"]!["linux"] = "48 8B 1D ? ? ? ? 48 85 DB";
        var original = data.DeepClone();
        var hints = new Dictionary<string, GlobalHint> { ["Example"] = new("Read cache", LoadAndTestAfterString: true) };
        var row = Assert.Single(Repair.Run(old, updated, data, hints));
        Assert.Equal("target global evidence missing or ambiguous", row.Reason);
        Assert.True(JsonNode.DeepEquals(original, data));
    }

    [Fact]
    public void AmbiguousShortPointerPatternCanOnlyExtendThroughAUniqueInstruction()
    {
        const string load = "48 8B 1D F2 1F 00 00 48 85 DB 75 01 ";
        var old = PointerImage(load + "E9 00 00 00 00");
        var updated = PointerImage(load + "E9 00 00 00 00 " + load + "EB 00");
        var data = Data();
        data["Example"]!["signatures"]!["linux"] = "48 8B 1D ? ? ? ? 48 85 DB 75";
        var hints = new Dictionary<string, GlobalHint> { ["Example"] = new("Read cache", LoadAndTestAfterString: true) };
        Assert.Null(Pattern.Generate(updated, 7));
        var row = Assert.Single(Repair.Run(old, updated, data, hints));
        Assert.Equal(2, row.After.Length);
        Assert.Equal("48 8B 1D ? ? ? ? 48 85 DB 75 ? E9 ? ? ? ?", row.Replacement);
        Assert.Equal([7], Pattern.Scan(updated.Code, row.Replacement!));
    }

    [Fact]
    public void InvalidImagesAndPlatformMismatchFail()
    {
        Assert.Throws<InvalidDataException>(() => Server.Read("\u007fELF"u8.ToArray()));
        Assert.Throws<BadImageFormatException>(() => Server.Read([1, 2, 3]));
        Assert.Throws<InvalidDataException>(() => Repair.Run(Image(Body), Image(Body) with { Platform = "windows" }, Data()));
    }

    [Theory]
    [InlineData("stable", "unchanged")]
    [InlineData("moved", "review")]
    [InlineData("missing neighbor", "review")]
    [InlineData("forward tie", "review")]
    [InlineData("reverse tie", "review")]
    public void DuplicateSlotsRequireSixNeighborsAndAnUnambiguousRoundTrip(string scenario, string status)
    {
        var old = Image(Other, Body);
        var updated = Image(Other, Changed);
        int other = old.Entries[0], method = old.Entries[1];
        int[] table = [other, other, other, method, other, other, other, method];
        int[] tied = [.. table, other, other, other];
        old.Tables["Cache"] = scenario == "reverse tie" ? tied : table;
        updated.Tables["Cache"] = scenario switch
        {
            "forward tie" => tied,
            "moved" => [other, .. table],
            "missing neighbor" => [method, .. table[1..]],
            _ => table
        };
        var data = JsonNode.Parse("""{"Clear":{"offsets":{"linux":3}}}""")!.AsObject();
        var result = Assert.Single(Slots.Run(old, updated, data, new Dictionary<string, string> { ["Clear"] = "Cache" }));
        Assert.Equal(status, result.Status);
        Assert.Equal(3, (int)data["Clear"]!["offsets"]!["linux"]!);
        Assert.DoesNotContain(result.Candidates!, c => c.Verified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyDistinctVirtualMethodsWithAlignedNeighborsCanMove(bool duplicate)
    {
        var old = Image(Other, Body, [0x31, 0xC0, 0xC3], [0xC3]);
        var updated = Image([0x53, 0x5B, 0xC3], Other, Changed, [0x31, 0xC0, 0xC3], [0xC3], Body);
        old.Tables["CBaseEntity"] = old.Entries;
        updated.Tables["CBaseEntity"] = duplicate ? updated.Entries : updated.Entries[..5];
        var data = JsonNode.Parse("""
            {"CBaseEntity_Teleport":{"offsets":{"linux":1,"windows":8}},
             "CTakeDamageInfo_HitGroup":{"offsets":{"linux":1}}}
            """)!.AsObject();
        var methods = new Dictionary<string, string> { ["CBaseEntity_Teleport"] = "CBaseEntity" };
        var result = Assert.Single(Slots.Run(old, updated, data, methods));
        Assert.Equal(old.Address(old.Entries[1]), result.BeforeRva);
        Assert.Equal(3, result.Candidates!.Length);
        Assert.Equal(updated.Address(updated.Entries[2]), result.Candidates[0].Rva);
        Assert.Equal(result.Candidate, result.Candidates[0].Slot);
        Assert.Equal(duplicate ? "review" : "proposed", result.Status);
        Assert.Equal(duplicate ? 1 : 2, (int)data["CBaseEntity_Teleport"]!["offsets"]!["linux"]!);
        Assert.Equal(8, (int)data["CBaseEntity_Teleport"]!["offsets"]!["windows"]!);
        Assert.Equal(1, (int)data["CTakeDamageInfo_HitGroup"]!["offsets"]!["linux"]!);
        updated.Tables.Clear();
        Assert.Equal("review", Assert.Single(Slots.Run(old, updated, data, methods)).Status);
    }
}
