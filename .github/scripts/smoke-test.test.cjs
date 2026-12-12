const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { authorize, isMaintainerRequest, report, resultSummary, versionSummary } = require('./smoke-test.cjs');
const { parseMetamodVersion } = require('../../eng/smoke-version.cjs');

const head = 'a'.repeat(40);
const sha = 'c'.repeat(40);
const buildVersion = '1.0.382-PullRequest1413.15';
function request({ permission = 'write', role = 'maintain', body = '/smoke-test', state = 'open', pullRequest = true,
  eventName = 'issue_comment', prNumber = '42' } = {}) {
  const calls = [];
  const outputs = {};
  const scheduled = eventName === 'schedule';
  const run = {
    id: 456, event: scheduled ? 'push' : 'pull_request', conclusion: 'success',
    head_sha: scheduled ? sha : head, head_branch: scheduled ? 'main' : 'feature',
    head_repository: { id: 88 }, pull_requests: [{ number: Number(prNumber) }],
  };
  const artifacts = ['linux', 'api', `native-tests-${sha}`].map((kind) => ({
    name: `counterstrikesharp-${kind}-${buildVersion}`, expired: false,
  }));
  const context = {
    sha: scheduled ? sha : 'd'.repeat(40), ref: 'refs/heads/main',
    repo: { owner: 'owner', repo: 'repo' }, actor: 'maintainer', serverUrl: 'https://github.com', runId: 123,
    eventName,
    payload: eventName === 'workflow_dispatch' ? { inputs: { pr_number: prNumber } } : {
      issue: { number: 42, pull_request: pullRequest ? {} : undefined },
      comment: { body, user: { login: 'maintainer', type: 'User' } },
    },
  };
  const github = { rest: {
    repos: { getCollaboratorPermissionLevel: async (args) => {
      calls.push(['permission', args]);
      return { data: { permission, role_name: role } };
    } },
    pulls: { get: async (args) => {
      calls.push(['pull', args]);
      return { data: { state, number: args.pull_number, head: { sha: head, repo: { id: 88 }, ref: 'feature' }, merge_commit_sha: sha } };
    } },
    actions: {
      listWorkflowRuns: async (args) => { calls.push(['runs', args]); return { data: { workflow_runs: [run] } }; },
      listWorkflowRunArtifacts: async (args) => { calls.push(['artifacts', args]); return { data: { artifacts } }; },
    },
    checks: { create: async (args) => { calls.push(['check', args]); return { data: { id: 1 } }; } },
    issues: { createComment: async (args) => { calls.push(['comment', args]); return { data: { id: 2 } }; } },
  } };
  const core = { info() {}, setFailed: (message) => { calls.push(['failed', message]); }, setOutput: (key, value) => { outputs[key] = value; } };
  return { github, context, core, calls, outputs, run, artifacts };
}

test('maintainer command checks the PR head and deploys its matching merge build', async () => {
  const input = request();
  await authorize(input);
  assert.equal(input.outputs.approved, 'true');
  assert.equal(input.outputs.head_sha, head);
  assert.equal(input.outputs.sha, sha);
  assert.equal(input.outputs.build_id, 456);
  assert.equal(input.outputs.version, buildVersion);
  assert.deepEqual(input.calls.find(([name]) => name === 'runs')[1], {
    ...input.context.repo, workflow_id: 'build-and-publish.yml', event: 'pull_request', head_sha: head, status: 'success',
  });
  assert.equal(input.calls.find(([name]) => name === 'artifacts')[1].run_id, 456);
  assert.equal(input.calls.find(([name]) => name === 'check')[1].head_sha, head);
});

test('a fork build with no associated PR must match the source repository and branch', async () => {
  for (const repo of [88, 99]) {
    const input = request();
    input.run.pull_requests = [];
    input.run.head_repository.id = repo;
    await authorize(input);
    assert.equal(input.outputs.build_id, repo === 88 ? 456 : undefined);
  }
});

test('scheduled runs select a main push for the scheduled SHA without PR activity', async () => {
  const input = request({ eventName: 'schedule' });
  await authorize(input);
  assert.equal(input.outputs.build_id, 456);
  assert.equal(input.outputs.sha, sha);
  assert.deepEqual(input.calls, [
    ['runs', { ...input.context.repo, workflow_id: 'build-and-publish.yml', event: 'push', branch: 'main', head_sha: sha, status: 'success' }],
    ['artifacts', { ...input.context.repo, run_id: 456 }],
  ]);
  input.context.ref = 'refs/heads/other';
  await assert.rejects(authorize(input), /main/);
});

for (const [scenario, change] of Object.entries({
  'old head': ({ run }) => { run.head_sha = 'b'.repeat(40); },
  'wrong PR': ({ run }) => { run.pull_requests[0].number = 111; },
  'failed build': ({ run }) => { run.conclusion = 'failure'; },
  'wrong event': ({ run }) => { run.event = 'push'; },
  'missing plugin': ({ artifacts }) => { artifacts.pop(); },
  'expired API': ({ artifacts }) => { artifacts[1].expired = true; },
  'old merge': ({ artifacts }) => { artifacts[2].name = artifacts[2].name.replace(sha, head); },
  'different Linux version': ({ artifacts }) => { artifacts[0].name += '.old'; },
})) {
  test(`rejects unusable build: ${scenario}`, async () => {
    const input = request();
    change(input);
    await authorize(input);
    assert.equal(input.outputs.build_id, undefined);
    assert.equal(input.calls.at(-1)[0], 'failed');
  });
}

test('admin can trigger', async () => {
  const input = request({ permission: 'admin', role: 'admin' });
  await authorize(input);
  assert.equal(input.outputs.approved, 'true');
});

for (const role of ['write', 'read', 'triage', 'none']) {
  test(`${role} permission cannot trigger a server run`, async () => {
    const input = request({ permission: role, role });
    await authorize(input);
    assert.equal(input.outputs.approved, undefined);
    assert.ok(input.calls.every(([name]) => name === 'permission'));
  });
}

for (const options of [{ body: '/smoke-test something' }, { state: 'closed' }, { pullRequest: false }]) {
  test(`ignores invalid request ${JSON.stringify(options)}`, async () => {
    const input = request(options);
    await authorize(input);
    assert.equal(input.outputs.approved, undefined);
    assert.ok(!input.calls.some(([name]) => name === 'check'));
  });
}

test('an unauthorized rerun actor cannot reuse a maintainer request', async () => {
  const input = request();
  // context.actor is used when running locally without TRIGGERING_ACTOR.
  input.context.actor = 'other';
  input.github.rest.repos.getCollaboratorPermissionLevel = async ({ username }) => ({
    data: { permission: 'write', role_name: username === 'maintainer' ? 'maintain' : 'write' },
  });
  await authorize(input);
  assert.equal(input.outputs.approved, undefined);
});

test('manual dispatch targets the input PR and snapshots its latest head', async () => {
  const input = request({ eventName: 'workflow_dispatch', prNumber: '123' });
  await authorize(input);
  assert.equal(input.outputs.approved, 'true');
  assert.equal(input.outputs.sha, sha);
  assert.equal(input.calls.find(([name]) => name === 'pull')[1].pull_number, 123);
  assert.equal(input.calls.find(([name]) => name === 'comment')[1].issue_number, 123);
  assert.equal(input.calls.find(([name]) => name === 'check')[1].head_sha, head);
});

test('manual dispatch does not bypass maintainer permissions', async () => {
  const input = request({ eventName: 'workflow_dispatch', role: 'write' });
  await authorize(input);
  assert.equal(input.outputs.approved, undefined);
  assert.ok(input.calls.every(([name]) => name === 'permission'));
});

test('manual dispatch ignores closed PRs', async () => {
  const input = request({ eventName: 'workflow_dispatch', state: 'closed' });
  await authorize(input);
  assert.equal(input.outputs.approved, undefined);
});

for (const prNumber of ['', '0', '-1', '1.5', '1e2', '123; echo unsafe', '9007199254740992', null]) {
  test(`manual dispatch rejects invalid PR number: ${JSON.stringify(prNumber)}`, async () => {
    const input = request({ eventName: 'workflow_dispatch', prNumber });
    await assert.rejects(authorize(input), /positive integer/);
    assert.equal(input.calls.length, 0);
  });
}

test('deployment permission recheck rejects an unauthorized manual rerun actor', async () => {
  const input = request({ eventName: 'workflow_dispatch' });
  const previous = process.env.TRIGGERING_ACTOR;
  try {
    process.env.TRIGGERING_ACTOR = 'other';
    input.github.rest.repos.getCollaboratorPermissionLevel = async ({ username }) => ({
      data: { permission: 'write', role_name: username === 'maintainer' ? 'maintain' : 'write' },
    });
    assert.equal(await isMaintainerRequest(input), false);
  } finally {
    if (previous === undefined) delete process.env.TRIGGERING_ACTOR;
    else process.env.TRIGGERING_ACTOR = previous;
  }
});

const passing = { total: 2, passed: 1, failed: 0, skipped: 1, errors: [], tests: [{ outcome: 'passed' }, { outcome: 'skipped' }] };
test('summarizes passing results including skips', () => {
  assert.equal(resultSummary(passing).success, true);
  assert.match(resultSummary(passing).text, /1 passed/);
});
test('test failures, runner errors, zero tests and all-skipped runs cannot pass', () => {
  assert.equal(resultSummary({ ...passing, errors: ['cleanup failure'] }).success, false);
  assert.equal(resultSummary({ ...passing, passed: 0, failed: 1, tests: [{ outcome: 'failed' }, { outcome: 'skipped' }] }).success, false);
  assert.equal(resultSummary({ total: 0, passed: 0, failed: 0, skipped: 0, errors: [], tests: [] }).success, false);
  assert.equal(resultSummary({ total: 1, passed: 0, failed: 0, skipped: 1, errors: [], tests: [{ outcome: 'skipped' }] }).success, false);
});
test('rejects malformed or inconsistent artifact counts', () => {
  for (const report of [{}, { ...passing, total: 99 }, { ...passing, passed: '1' }, { ...passing, tests: [] }]) {
    assert.throws(() => resultSummary(report));
  }
});
const version = {
  ClientVersion: '2000899', ServerVersion: '2000899', PatchVersion: '1.41.7.8',
  SourceRevision: '10948930', VersionDate: 'Aug 28 2026', VersionTime: '13:05:38',
  MetamodVersion: '2.0.0-dev+1405',
};
test('extracts the running Metamod build from meta version', () => {
  const response = [
    ' Metamod:Source Version Information',
    '    Metamod:Source version 2.0.0-dev+1405',
    '    Plugin interface version: 17:14',
  ].join('\r\n');
  assert.equal(parseMetamodVersion(response), version.MetamodVersion);
  assert.equal(parseMetamodVersion('Metamod:Source version 2.0.0\n'), '2.0.0');
  assert.equal(parseMetamodVersion('Unknown command: meta'), null);
  assert.equal(parseMetamodVersion('Metamod:Source version 2.0.0 @everyone'), null);
});
test('reports CS2 and Metamod versions together', () => {
  assert.match(versionSummary(version), /1\.41\.7\.8/);
  assert.match(versionSummary(version), /server 2000899/);
  assert.match(versionSummary(version), /10948930 — Aug 28 2026 13:05:38/);
  assert.match(versionSummary(version), /Metamod:\*\* 2\.0\.0-dev\+1405/);
});
test('keeps CS2 details when the Metamod version is missing or invalid', () => {
  for (const MetamodVersion of [undefined, null, ['2.0.0'], '2.0.0\n@everyone', '2.0.0[link](url)', '2.0.0' + '1'.repeat(100)]) {
    const text = versionSummary({ ...version, MetamodVersion });
    assert.match(text, /1\.41\.7\.8/);
    assert.match(text, /Metamod:\*\* unavailable/);
  }
});
test('never renders arbitrary server-controlled Markdown', () => {
  assert.throws(() => versionSummary({ ...version, PatchVersion: '[click](https://example.org)' }));
  assert.throws(() => versionSummary({ ...version, VersionDate: '@everyone' }));
});

for (const scenario of ['success', 'manual-dispatch', 'schedule', 'new-head', 'new-base', 'build-failure', 'wrong-commit', 'timeout', 'cancelled']) {
  test(`reports smoke results: ${scenario}`, async () => {
    const originalCwd = process.cwd();
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'smoke-report-'));
    const values = {
      TESTED_SHA: sha, HEAD_SHA: head, CHECK_ID: '1', COMMENT_ID: '2',
      BUILD_ID: scenario === 'build-failure' ? '' : '456',
      SMOKE_RESULT: { 'build-failure': 'skipped', cancelled: 'cancelled', timeout: 'failure' }[scenario] || 'success',
    };
    const originalEnv = Object.fromEntries(Object.keys(values).map((key) => [key, process.env[key]]));
    try {
      process.chdir(directory);
      Object.assign(process.env, values);
      fs.mkdirSync('smoke-results');
      if (!['build-failure', 'timeout', 'cancelled'].includes(scenario)) {
        const testedCommit = scenario === 'wrong-commit' ? head : sha;
        fs.writeFileSync('smoke-results/smoke-results.json', JSON.stringify({ ...passing, testedCommit }));
        fs.writeFileSync('smoke-results/server-version.json', JSON.stringify(version));
      }
      const input = request({
        'manual-dispatch': { eventName: 'workflow_dispatch', prNumber: '123' },
        schedule: { eventName: 'schedule' },
      }[scenario]);
      const published = {};
      input.github.rest.pulls.get = async ({ pull_number }) => {
        assert.notEqual(scenario, 'schedule');
        assert.equal(pull_number, scenario === 'manual-dispatch' ? 123 : 42);
        return { data: {
          head: { sha: scenario === 'new-head' ? 'b'.repeat(40) : head },
          merge_commit_sha: scenario === 'new-base' ? 'e'.repeat(40) : sha,
        } };
      };
      input.github.rest.checks.update = async (args) => { published.check = args; };
      input.github.rest.issues.updateComment = async (args) => { published.comment = args; };
      input.core.summary = { addRaw(text) { published.summary = text; return this; }, async write() {} };
      await report(input);
      if (['success', 'manual-dispatch', 'schedule'].includes(scenario)) {
        assert.ok(published.summary.includes(version.MetamodVersion));
      }
      if (scenario === 'schedule') {
        assert.equal(published.check, undefined);
        assert.equal(published.comment, undefined);
        assert.match(published.summary, /actions\/runs\/456/);
        assert.match(published.summary, /1 passed/);
        return;
      }
      assert.equal(published.check.status, 'completed');
      const passed = ['success', 'manual-dispatch', 'new-head', 'new-base'].includes(scenario);
      assert.equal(published.check.conclusion, passed ? 'success' : scenario === 'cancelled' ? 'cancelled' : 'failure');
      assert.match(published.comment.body, new RegExp(head));
      if (scenario === 'build-failure') assert.match(published.comment.body, /No matching Build/);
      else {
        assert.match(published.comment.body, new RegExp(sha));
        assert.match(published.comment.body, /actions\/runs\/456/);
      }
      assert.match(published.comment.body, /actions\/runs\/123/);
      if (scenario === 'new-head' || scenario === 'new-base') assert.match(published.comment.body, /base has changed/);
      if (scenario === 'wrong-commit') assert.equal(input.calls.at(-1)[0], 'failed');
      if (scenario === 'success') {
        assert.match(published.comment.body, /CS2:\*\* 1\.41\.7\.8/);
        assert.ok(published.comment.body.includes(version.MetamodVersion));
        assert.ok(published.check.output.summary.includes(version.MetamodVersion));
      }
      if (scenario === 'timeout') assert.match(published.comment.body, /No valid, complete native test report/);
    } finally {
      process.chdir(originalCwd);
      fs.rmSync(directory, { recursive: true, force: true });
      for (const [key, value] of Object.entries(originalEnv)) {
        if (value === undefined) delete process.env[key];
        else process.env[key] = value;
      }
    }
  });
}
