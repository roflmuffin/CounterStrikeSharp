# Game server smoke tests

The smoke workflow reuses the Linux binary, published API and `NativeTestsPlugin`
from one successful **Build & Publish** run. It never compiles code. The daily
run at **03:00 UTC** uses the `main` commit at the time of the scheduled event.
It shares the server lock with PR runs and writes an Actions summary without
posting a PR comment. The schedule takes effect once the workflow is on `main`.

## PR requests

Wait for **Build & Publish** to pass on the PR before requesting a smoke test.

A repository **maintainer or admin** can request a run with a new PR comment.

```text
/smoke-test
```

The workflow attaches a **Game server smoke test** check to the PR head.
Build & Publish checks out GitHub's temporary merge of that head into the base
branch, including for fork PRs. The report shows both the PR head and the
merge commit that ran on the server. It links to the source build and the smoke
run. Results include pass/fail/skip counts, the running Metamod version and
the CS2 patch, server/client versions, source revision and build date/time
from the server's `/game/csgo/steam.inf`.

Each request gets its own reply and check. If the PR or base changes during the run, the
reply warns that the result is outdated. Post another `/smoke-test` to test the
new head. Editing a comment does not trigger a run. Plain `write`, `triage`,
organization membership and previous contribution do not grant permission.

This check is optional. Keep it out of the required branch-protection checks.
The `issue_comment` workflow and trusted scripts must be on the default branch
before the command will work.

## Manual runs and testing workflow changes

Maintainers/admins can also use **Actions → PR smoke test → Run workflow**, choose
an automation branch, and enter the PR number. The equivalent GitHub CLI command is

```sh
gh workflow run pr-smoke-test.yml --ref my-smoke-test-branch -f pr_number=123
```

The selected branch supplies the **workflow and deployment/reporting scripts**.
The PR number selects the **current PR and merge build to test**.
Manual runs use the same permission checks, server lock, checks and PR replies.

If GitHub has registered the workflow but the Actions UI does not list it,
use its numeric ID with `gh workflow run` and the same `--ref` and `-f` arguments.

**Only select an automation branch you trust.** Its scripts run with deployment
secrets and reporting permissions. If the `smoke-test` environment restricts
branches to the default branch, explicitly allow the trusted development branch
for this test (and remove that exception afterward). Prefer required reviewers;
do not broadly allow arbitrary PR branches to use this environment.

## Repository setup

1. Provision a **dedicated, disposable Linux CS2 test server** managed by
   Pterodactyl, with Metamod, CS#, and the .NET 10 runtime installed. Configure a
   playable map, RCON, bots and an actively ticking server (for example,
   `sv_hibernate_when_empty 0`). Tests modify entities, players, bots and convars;
   do not use a production server. Avoid other plugins and automatic updates or
   restarts during tests. CS# must auto-load `NativeTestsPlugin` at startup.
2. Allow the GitHub-hosted runner to reach RCON, SFTP and the panel API. Pin and
   verify the SFTP host key; host verification is not disabled.
3. Create a GitHub environment named **`smoke-test`**. Store these environment
   secrets (not repository-wide secrets):

   | Secret | Purpose |
   | --- | --- |
   | `GS_HOST`, `GS_PORT`, `GS_PASS` | RCON host, port and password |
   | `SFTP_HOST` | SFTP URL, e.g. `sftp://host:2022` |
   | `SFTP_USER`, `SFTP_PASS` | SFTP credentials for the dedicated server |
   | `SFTP_KNOWN_HOSTS` | Verified OpenSSH known_hosts entry; use `[host]:port` for a nonstandard port |
   | `PTERO_URL` | Panel base URL, e.g. `https://panel.example.com` |
   | `PTERO_API_KEY` | Client API key with resources/read and power control for this server only |
   | `PTERO_SERVER_ID` | Server identifier for `/api/client/servers/{identifier}` |

   Optional environment variables:

   | Variable | Default |
   | --- | --- |
   | `GS_ADDON_DIR` | `/game/csgo/addons/counterstrikesharp` |
   | `GS_STEAM_INF` | `/game/csgo/steam.inf` |
   | `GS_RESTART_TIMEOUT` | `120` seconds per stop/start readiness wait |
   | `GS_TEST_TIMEOUT` | `600` seconds for the test report |

   Paths are SFTP-visible absolute paths. If increasing timeouts substantially,
   also increase the smoke job's 25-minute timeout.
4. Consider environment required reviewers as an additional approval barrier.
   Restrict deployment branches to the default branch for normal comment runs;
   manual runs use the selected automation branch (see above). Allow Actions to
   read build artifacts. Only the authorization and reporting jobs need write
   access to checks and PR comments.

## What runs

- Build & Publish runs `CounterStrikeSharp.API.Tests`, publishes the API and
  builds the test plugin against it. The plugin artifact name includes the
  checkout SHA and version. Linux and API artifacts use the same version.
- The smoke workflow selects the latest successful Build & Publish run for
  the requested PR head or `main` push. It checks the plugin's checkout SHA
  against the current merge or `main` commit and downloads all three artifacts
  by run ID. Missing, expired or mismatched artifacts fail before deployment.
  If the base changed, update the PR branch to get a new merge build.
- Stop the game server, deploy the native binaries/configs and replace the API
  and test-plugin directories, then start the server and wait for RCON.
- Read `steam.inf` **after startup**, since the panel may update CS2 on startup.
  Query `meta version` over RCON for the loaded Metamod build. If the version
  is missing or invalid, report `unavailable` and continue testing.
- Run `css_smoke_test <unique-run-id>` through RCON. The native plugin discovers
  all tests, excluding `Category=Benchmark` and benchmark-named classes/methods.
  Add `[Trait("Category", "Benchmark")]` to any new benchmark classes.
- Wait for an atomically published JSON report matching this run's unique ID.
  Async/frame-based tests are awaited. Missing/stale/malformed reports, timeouts,
  build/deployment errors, failed tests, runner/cleanup errors, zero tests and
  all-skipped runs fail the check. Skipped tests are counted and shown.

Artifacts include individual native test outcomes and failure messages/stack
traces (`smoke-results.json`), a Markdown summary, the original `steam.inf` and
parsed `server-version.json`. The Metamod version is stored as `MetamodVersion`
in `server-version.json` and `metamodVersion` in `smoke-results.json`. Both use
`null` when unavailable. The linked Build & Publish run holds the managed
unit-test TRX results.

The shared server is serialized across PRs and scheduled runs with `cancel-in-progress: false`.
GitHub keeps only one pending job per concurrency group, so a newer queued job
can replace an older pending one. Rerunning a failed deployment reuses the
selected build. Post a fresh comment for the latest head. The workflow checks
maintainer permissions again before each PR deployment, including reruns.

## Trust and operational boundaries

PR code is built on isolated GitHub-hosted jobs with no server secrets and no
write-enabled repository token. The deployment and reporting jobs use automation
from the default-branch commit for comment and scheduled runs, or the explicitly selected
workflow commit for manual runs. They do not follow the target PR head for
scripts. Downloaded artifacts are treated as data on these runners; reports are
validated rather than rendered as arbitrary Markdown.

**A maintainer command authorizes arbitrary PR code to execute on the game
server.** Review the PR before requesting a run. Keep that server/container and
its network isolated from production and other tenants; use least-privilege,
server-scoped panel/SFTP credentials. Code running there can access the server's
files and RCON configuration. This is not a sandbox for hostile plugins.

The runner does not restore the previous installation: the tested build is left
on the dedicated server, and an upload failure can leave it stopped. Reprovision
it after testing suspicious changes or before relying on a clean baseline. Do
not run the local benchmark runner concurrently with this workflow.

## Local development

`eng/run-smoke-tests.ts` takes **prebuilt** artifacts and reads configuration from
the process environment (it deliberately does not load `.env`):

```text
payload/native/  # contents of counterstrikesharp-linux-<version> including addons/
payload/api/     # net10.0/publish/ from counterstrikesharp-api-<version>
payload/plugin/  # contents of counterstrikesharp-native-tests-<checkout-sha>-<version>
```

With RCON/SFTP/panel configuration exported and SSH known_hosts configured:

```sh
deno run --allow-run --allow-read --allow-env --allow-net --allow-write \
  eng/run-smoke-tests.ts payload TestResults/Smoke
```

Automation validation (no game server needed):

```sh
node --test .github/scripts/smoke-test.test.cjs
deno check eng/run-smoke-tests.ts
deno lint eng/run-smoke-tests.ts
```

`eng/run-benchmarks.ts`, `css_itest <filter>` and `css_run_tests` retain their
existing behavior. For a manual non-benchmark server run, use
`css_smoke_test manual-1` from the server console/RCON and read
`NativeTestsPlugin/smoke-results.json`.
