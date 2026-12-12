# SignatureLab

Compare CS2 server builds without executing them. The tool proposes changes to CounterStrikeSharp server signatures and virtual method slots. It preserves unresolved values and edits that have diverged from the pinned reference.

## GitHub Actions

[Sync gamedata](../../.github/workflows/sync-gamedata.yaml) runs daily at 08:00 UTC on `main`. Manual runs on other branches generate a preview in the job summary. Only `main` opens or updates a PR. The Ubuntu job installs .NET 10 and Temurin 25, checks the SHA-256 digests of DepotDownloader 3.4.0 and Ghidra 12.2, runs the tests, and anonymously downloads the baseline and current Windows and Linux server libraries for Steam app 730.

| Repository setting        | Purpose                                                                                                           |
| ------------------------- | ----------------------------------------------------------------------------------------------------------------- |
| `AUTOMATED_PR_PAT` secret | Create or update the gamedata PR using the same token as [sync-schema](../../.github/workflows/sync-schema.yaml). |
| `OPENAI_API_KEY` secret   | Optional. Enable automatic comparisons of eligible ambiguous entries.                                             |
| `OPENAI_MODEL` variable   | Optional. Defaults to [`gpt-5.4-mini`](https://developers.openai.com/api/docs/models/gpt-5.4-mini).               |

The job also verifies and extracts the [BinDiff 8 CLI](https://github.com/google/bindiff/releases/tag/v8) and checks for SQLite. If this optional step fails, the job continues with the local matcher.

Only the decision step receives the OpenAI key. For each eligible entry it sends the symbol, platform, matching scores, BinDiff evidence when available, slot information and up to 5,000 characters of decompiled pseudo-C per site to the OpenAI Responses API with `store: false`. The model can select a locally checked candidate or abstain. The local tool supplies the actual pattern or slot. Missing context, an absent key, a refusal, an invalid response or an API error leaves that entry unchanged.

The PR and job summary show each candidate as a unified Git diff against the same baseline pseudo-C. A missing or ambiguous baseline produces separate excerpts. These excerpts and the decision evidence can become public. Check both platforms on a test server before merging.

## Rolling baseline

[baseline.csv](baseline.csv) pins one build, both depot manifests and their file checksums. Actions reads the gamedata from the last commit that changed this file. This protects later manual edits. The initial build is 26798866, the latest available reference with a unique original Windows `RemovePlayerItem` match.

The workflow raises one PR for changes to `baseline.csv`, `gamedata.json` or both. A baseline-only PR keeps the reference current when no signatures or slots need changing. Merging the PR promotes the new baseline. Closing it leaves the old baseline in use. The workflow never merges automatically. Identical manifests skip matching, decompilation and API calls.

The sync fills gaps in the pinned gamedata from the working tree for each platform. It checks new server signatures just like existing ones. It also checks new slot values for methods listed in [hints.json](SignatureLab/hints.json). Removing a platform value drops it from review. If a pinned server signature still has a value but its library changed or disappeared, the sync preserves the edit and holds the baseline for review. Even an exact match to a proposed server pattern cannot verify a different library.

The sync preserves manual edits. For example, if you fix a signature after a failed comparison, the next run checks your pattern against the target build. It must match exactly once in the entire target binary, inside the code section. The same check applies to a signature with no baseline match. A manually edited slot must match a verified candidate or a candidate with an identical instruction fingerprint and at least two matching neighbors. The report lists successful checks under **Manual edits that match the target build**. A failed check leaves the value in review and keeps the old baseline.

Every signature carried forward must meet the same target uniqueness rule. An unresolved signature also needs one baseline hit and either a perfect instruction score or an interior site with no confirmed function entry. An unresolved slot must retain its index, an identical instruction fingerprint and at least two matching neighbors. The report records which baseline the PR will use.

If Ghidra cannot decompile a site, the job logs the error and the report marks the pseudo-C as unavailable. Other proposals are kept. Missing output or a result set that does not match the requested addresses still fails the run.

The job caches the verified server libraries in Actions under the manifest checksum. Game binaries stay out of Git. If a cache expires and Steam has retired anonymous access, supply a verified pair under `servers/<build>/` locally or pin an accessible pair with its matching gamedata. [manifests.csv](manifests.csv) and [Replay.cs](SignatureLab/Replay.cs) are fixed historical test fixtures, independent of the rolling baseline.

## Local run

From `eng/SignatureLab`, use .NET SDK 10, Git and [DepotDownloader](https://github.com/SteamRE/DepotDownloader/releases/tag/DepotDownloader_3.4.0) on PATH or set `DEPOT_DOWNLOADER` to its absolute path. For pseudo-C and model comparison, install JDK 25 and set `GHIDRA_HOME` to the [Ghidra directory](https://github.com/NationalSecurityAgency/ghidra/releases/tag/Ghidra_12.2_build) containing `support/analyzeHeadless`. Without Ghidra the local report omits pseudo-C.

```sh
dotnet test -c Release
lab=SignatureLab/bin/Release/net10.0/SignatureLab.dll
dotnet "$lab" update reports/new
```

Use a fresh output directory. By default the local command pairs the baseline with the working tree gamedata. Pass the matching gamedata file as a final argument if it differs. Exit code 0 means no outstanding review, 1 means some entries need review, and 2 means the run failed.

To enable the optional structural comparison locally, set `BINDIFF` to the absolute path of the BinDiff 8 executable and put the `sqlite3` CLI with JSON output support on PATH. The same setting enables the native integration test in `dotnet test -c Release`. The fallback runs during `update`. The standalone matcher and historical `replay` retain their original behavior.

Run `dotnet "$lab" decide reports/new` with `OPENAI_API_KEY` in the environment for optional model decisions. Inspect `gamedata.proposed.json`, `comparison.json` and `review.md` in that directory. Both commands leave the repository gamedata and baseline untouched.

The historical replay verifies the SHA-1 of each library, downloads missing libraries and pinned gamedata, checks seven transitions on each platform, and independently scans the resulting patterns.

```sh
dotnet "$lab" replay reports/another-replay
```

## Matching and hints

A previously unique pattern may match multiple functions after an update. The matcher ranks functions by shared sequences of three instructions, weighting uncommon sequences more heavily. A local replacement requires a clear winner in both directions. Every proposed signature, including each candidate eligible for model selection, must match exactly once in the full target binary at the intended instruction. If a masked pattern still matches elsewhere, the matcher tries longer instruction prefixes or leaves the entry for review.

For virtual methods, the matcher locates primary vtables through runtime type information and compares the body and up to three neighbors on each side. For example, `CCSPlayerController_Respawn` moved from slot 270 to 274 on Windows and 272 to 276 on Linux between builds 25218825 and 26798866. Slots are zero-based. Data field offsets stay untouched.

Duplicate method bodies can confirm an unchanged slot only when the instruction fingerprints are identical, all six neighbors match and both directions clearly select that slot. A moved duplicate stays unresolved.

### Structural comparison

After checking repository edits, the sync runs BinDiff once per changed platform with weak signatures, weak slots or duplicate method bodies. It skips truncated results and sites without a single baseline function. It exports control flow and direct calls using Iced and the same function boundaries as the local matcher. It verifies the input hashes and function addresses in the resulting database before requesting pseudo-C. The temporary exports and database are deleted after use. A missing tool, timeout or invalid database leaves the local results in place.

For example, if the matcher lists functions A, B and C but BinDiff maps the old function to D, the comparison includes D as additional evidence. If BinDiff selects B, its similarity and confidence appear alongside B's original scores. The model can compare all the excerpts and abstain if the strongest match is ineligible. Only locally verified choices can be applied. If there are no verified choices, no API request is made. BinDiff alone cannot change gamedata or advance the baseline.

For a vtable, a direct match must occur exactly once in the target class's table. The sync also looks up to six slots to each side for the nearest matched methods with unique pointers in both tables and BinDiff confidence of at least 0.90. If both imply the same shift, the report marks that slot with neighbor evidence. The unresolved table lists the suggestions even if the PR runs out of room for excerpts.

### Hints

[Hints](SignatureLab/hints.json) map gamedata names to classes and optional platform-specific evidence. For example, a consumer reading a global pointer can specify a nearby string and an optional class.

```json
{
    "vtables": { "Cache_Clear": "Cache" },
    "globals": {
        "linux": {
            "Cache_Instance": { "nearString": "Cache full", "vtable": "Cache" },
            "Cache_First": { "nearString": "Read cache", "loadAndTestAfterString": true }
        }
    }
}
```

For globals, the first instruction must use RIP-relative addressing. By default the matcher requires two references to the same writable pointer and a reference to the exact string within 96 bytes. With `loadAndTestAfterString`, it looks up to 128 bytes after the string reference for a writable pointer load immediately followed by a null check of the same register. The register can change across builds. If an existing pattern matches multiple times, the matcher may extend that pattern while preserving all its fixed bytes.

Both builds must yield a single site. If a class is given, exactly one slot must reference the pointer. Use these rules only for pointer consumers because the site can be inside a method.
