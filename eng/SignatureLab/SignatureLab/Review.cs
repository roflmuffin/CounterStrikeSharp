using System.Net;
using System.Text;
using System.Text.Json;

namespace SignatureLab;

internal record Review(string Baseline, string Target, List<Entry> Entries)
{
    public bool Advance => Entries.All(e => e.CanAdvance());

    public void Save(string folder)
    {
        File.WriteAllText(Path.Combine(folder, "review.md"), Markdown());
        File.WriteAllText(Path.Combine(folder, "comparison.json"), JsonSerializer.Serialize(this, JsonSerializerOptions.Web));
    }

    private static string Label(string text) => WebUtility.HtmlEncode(string.Join(' ', text.Split((char[]?)null,
        StringSplitOptions.RemoveEmptyEntries))).Replace("`", "'").Replace("@", "&#64;").Replace("|", "&#124;");

    public string Markdown()
    {
        var changes = Entries.Where(e => e.Status == "proposed").ToArray();
        var pending = Entries.Where(e => e.Status == "review").ToArray();
        var confirmed = Entries.Where(e => e.Status == "confirmed").ToArray();
        var manual = Entries.Where(e => e.Status == "manual").ToArray();
        var page = new StringBuilder().AppendLine($"## CS2 build {Label(Target)}").AppendLine();
        if (Baseline == Target && Entries.Count == 0)
            return page.AppendLine("The public build matches the repository baseline.").ToString();
        page.AppendLine($"Compared with build {Label(Baseline)}. **{changes.Length} gamedata changes** and " +
                        $"**{pending.Length} unresolved entries**. Unresolved values are unchanged.").AppendLine();
        if (Baseline != Target)
            page.AppendLine(Advance ? $"Merging advances the baseline to build {Label(Target)}." :
                $"Keeping baseline {Label(Baseline)} because unresolved entries may have moved or stopped matching.").AppendLine();
        if (confirmed.Length > 0)
            page.AppendLine($"Kept {confirmed.Length} existing values after comparing ambiguous candidates.").AppendLine();
        if (changes.Length > 0)
        {
            page.AppendLine("| Platform | Entry | Change |").AppendLine("| --- | --- | --- |");
            foreach (var entry in changes)
            {
                var before = entry.Before[0];
                var after = entry.After[entry.Selected];
                var change = entry.Kind == "Vtable" ? $"slot `{before.Slot}` → `{after.Slot}`" : $"RVA `{before.Rva}` → `{after.Rva}`";
                page.AppendLine($"| {entry.Platform} | `{Label(entry.Name)}` | {change} |");
            }
            page.AppendLine();
        }
        if (manual.Length > 0)
        {
            page.AppendLine("### Manual edits that match the target build").AppendLine();
            foreach (var entry in manual)
            {
                var site = entry.After.Single();
                string match = site.Slot is int slot ? $"slot `{slot}`" : $"RVA `{site.Rva}`";
                page.AppendLine($"- {entry.Platform} · `{Label(entry.Name)}` · {match}");
            }
            page.AppendLine();
        }
        if (pending.Length > 0)
        {
            page.AppendLine("### Unresolved entries").AppendLine()
                .AppendLine("| Platform | Entry | Reason | BinDiff evidence |")
                .AppendLine("| --- | --- | --- | --- |");
            foreach (var entry in pending)
            {
                var suggestions = entry.After.Where(s => s.BinDiff != null).Select(site =>
                {
                    string location = site.Slot is int slot ? $"slot {slot}" : $"`{site.Rva}`";
                    if (site.BinDiff!.Confidence is double confidence)
                        location += FormattableString.Invariant($" (confidence {confidence:F3})");
                    if (site.BinDiff.SlotShift != null) location += " (neighbors)";
                    return location;
                });
                page.AppendLine($"| {entry.Platform} | `{Label(entry.Name)}` | {Label(entry.Reason ?? "review")} | {string.Join(", ", suggestions)} |");
            }
            page.AppendLine();
        }
        if (Entries.Count == manual.Length) return page.ToString();
        page.AppendLine("## Review").AppendLine()
            .AppendLine("Check unresolved entries and smoke-test both platforms before merging.").AppendLine()
            .AppendLine("Each diff compares the baseline (`-`) with one candidate (`+`). `/* match */` marks the entry or mapped line. " +
                        "Ghidra infers types and function boundaries. Similarity scores are not probabilities.").AppendLine();
        var tmp = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var entry in changes.Concat(pending).Concat(confirmed))
            {
                var block = new StringBuilder().AppendLine($"<details><summary>{entry.Platform} · {Label(entry.Name)} · " +
                    $"{Label(entry.Reason ?? entry.Status)}</summary>").AppendLine();
                if (entry.Decision is { } decision)
                    block.AppendLine($"Model `{Label(decision.Model)}` · **{Label(decision.Choice)}** · `{Label(decision.Evidence)}`").AppendLine();
                if (entry.Truncated) block.AppendLine("Only the first four raw matches per build are shown.").AppendLine();
                if (entry.Evidence is { } evidence)
                {
                    block.Append($"Global `{evidence.GlobalRva}` near `{Label(evidence.NearString)}`");
                    if (evidence.VTable != null) block.Append($" in `{Label(evidence.VTable)}` slot {evidence.Slot}");
                    block.AppendLine(".").AppendLine();
                }
                if (entry.Status == "proposed" && entry.Replacement != null)
                    block.AppendLine($"Proposed pattern `{Label(entry.Replacement)}`").AppendLine();
                Compare(block, entry, tmp.FullName);
                block.AppendLine("</details>").AppendLine();
                if (Encoding.UTF8.GetByteCount(page.ToString()) + Encoding.UTF8.GetByteCount(block.ToString()) > 60000)
                {
                    page.AppendLine("Further excerpts omitted to fit the PR description.");
                    break;
                }
                page.Append(block);
            }
        }
        finally { tmp.Delete(true); }
        return page.ToString();
    }

    private void Compare(StringBuilder block, Entry entry, string dir)
    {
        if (entry.Before.Length == 0) block.AppendLine("No baseline address resolved.").AppendLine();
        if (entry.Before.Length > 1) block.AppendLine("Multiple baseline matches. Showing separate excerpts.").AppendLine();
        string source = "";
        foreach (var site in entry.Before)
        {
            string code = Excerpt(block, site, "Baseline");
            if (entry.Before.Length == 1) source = code;
            if (code.Length > 0 && (entry.Before.Length > 1 || entry.After.Length == 0 ||
                                    entry.After.Any(s => s.Context?.Lines is not { Length: > 0 })))
                block.AppendLine("```c").Append(code).AppendLine("```").AppendLine();
        }
        if (entry.After.Length == 0) block.AppendLine("No candidate resolved.").AppendLine();
        for (int i = 0; i < entry.After.Length; i++)
        {
            var site = entry.After[i];
            string title = $"Candidate {(char)('A' + i)}" + (entry.Status == "proposed" && entry.Selected == i ? " (proposed)" : "");
            string code = Excerpt(block, site, title);
            if (code.Length == 0) continue;
            if (source.Length == 0 || source == code)
            {
                if (source == code) block.AppendLine("Identical excerpts.").AppendLine();
                block.AppendLine("```c").Append(code).AppendLine("```").AppendLine();
                continue;
            }
            File.WriteAllText(Path.Combine(dir, "before.c"), source);
            File.WriteAllText(Path.Combine(dir, "after.c"), code);
            string patch = Tool.Run("git", dir, 15, "diff", "--no-index", "--no-ext-diff", "--no-textconv",
                                    "--no-color", "-U12", "--", "before.c", "after.c");
            int hunk = patch.IndexOf("\n@@ ", StringComparison.Ordinal);
            if (hunk < 0) throw new InvalidDataException("Git did not return a unified diff.");
            block.AppendLine("```diff").AppendLine($"--- a/{Label(Baseline)}/{entry.Before[0].Rva}.c")
                 .AppendLine($"+++ b/{Label(Target)}/{site.Rva}.c").Append(patch[(hunk + 1)..]).AppendLine("```").AppendLine();
        }
    }

    private static string Excerpt(StringBuilder block, Site site, string heading)
    {
        block.Append($"**{heading}** · RVA `{site.Rva}`");
        if (site.Slot != null) block.Append($" · slot {site.Slot}");
        if (site.Score != null) block.Append(FormattableString.Invariant($" · similarity {site.Score:F3}"));
        if (site.Neighbors != null) block.Append($" · {site.Neighbors} matching neighbors");
        if (site.BinDiff is { Similarity: double similarity, Confidence: double confidence })
            block.Append(FormattableString.Invariant($" · BinDiff similarity {similarity:F3}, confidence {confidence:F3}"));
        if (site.BinDiff?.SlotShift is int shift)
            block.Append($" · BinDiff neighbors suggest slot shift {shift:+0;-0;0}");
        if (site.BinDiff != null && !site.Verified && site.VerifiedPattern == null) block.Append(" · review only");
        if (site.OriginalHit) block.Append(" · original pattern matches");
        if (site.Context is not { Lines: { Length: > 0 } lines } context)
        {
            block.AppendLine(" · pseudo-C unavailable").AppendLine();
            return "";
        }
        block.AppendLine($" · {context.Mapping}").AppendLine();
        int start = Math.Max(0, context.Focus - 5);
        IEnumerable<int> indices = Enumerable.Range(start, Math.Min(12, lines.Length - start));
        int body = Array.FindIndex(lines, line => line.Trim() == "{");
        if (context.Mapping == "Function entry" && context.Focus >= 0 && body >= context.Focus)
        {
            int separator = Array.FindIndex(lines, body + 1, string.IsNullOrWhiteSpace);
            int first = separator < 0 ? body + 1 : separator + 1;
            indices = Enumerable.Range(context.Focus, body - context.Focus + 1).Concat(Enumerable.Range(first, Math.Min(9, lines.Length - first)));
        }
        var code = new StringBuilder();
        if (!string.IsNullOrEmpty(context.Instruction)) code.AppendLine("// " + context.Instruction.Replace('`', '\''));
        foreach (int i in indices)
        {
            string line = lines[i].Replace('`', '\'').Replace('\r', ' ');
            if (string.IsNullOrWhiteSpace(line)) continue;
            code.Append(line[..Math.Min(180, line.Length)]).AppendLine(i == context.Focus ? "  /* match */" : "");
        }
        return code.ToString();
    }
}
