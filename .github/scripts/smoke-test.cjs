const fs = require('node:fs');

const checkName = 'Game server smoke test';
const runUrl = (context, id = context.runId) => `${context.serverUrl}/${context.repo.owner}/${context.repo.repo}/actions/runs/${id}`;

function requestPullNumber(context) {
  if (context.eventName === 'workflow_dispatch') {
    const value = context.payload.inputs?.pr_number;
    if (typeof value !== 'string' || !/^[1-9]\d*$/.test(value) || !Number.isSafeInteger(Number(value))) {
      throw new Error('pr_number must be a positive integer');
    }
    return Number(value);
  }
  const { issue, comment } = context.payload;
  if (context.eventName === 'issue_comment' && issue?.pull_request &&
      comment?.body.trim() === '/smoke-test' && comment.user.type === 'User') return issue.number;
  return undefined;
}

async function isMaintainerRequest({ github, context }) {
  // Check live repository permissions, not author_association (a contributor
  // or organization member is not necessarily a maintainer). Check reruns too.
  const requester = context.eventName === 'workflow_dispatch' ? context.actor : context.payload.comment?.user.login;
  if (!requester) return false;
  for (const username of new Set([requester, process.env.TRIGGERING_ACTOR || context.actor])) {
    const { data } = await github.rest.repos.getCollaboratorPermissionLevel({ ...context.repo, username });
    if (data.permission !== 'admin' && data.permission !== 'maintain' && data.role_name !== 'maintain') {
      return false;
    }
  }
  return true;
}

async function findBuild({ github, context }, pr, sha) {
  // GitHub indexes PR runs by head SHA, but checkout builds the merge commit.
  const head = pr ? pr.head.sha : sha;
  const event = pr ? 'pull_request' : 'push';
  const { data } = await github.rest.actions.listWorkflowRuns({
    ...context.repo, workflow_id: 'build-and-publish.yml', event, head_sha: head, status: 'success',
    ...(!pr && { branch: 'main' }),
  });
  const run = data.workflow_runs.find((run) => {
    if (run.event !== event || run.head_sha !== head || run.conclusion !== 'success') return false;
    if (!pr) return run.head_branch === 'main';
    // Fork runs can have an empty pull_requests array.
    if (run.pull_requests?.length) return run.pull_requests.some(({ number }) => number === pr.number);
    return pr.head.repo && run.head_repository?.id === pr.head.repo.id && run.head_branch === pr.head.ref;
  });
  if (!run) return;

  const { data: { artifacts } } = await github.rest.actions.listWorkflowRunArtifacts({ ...context.repo, run_id: run.id });
  const names = artifacts.filter((a) => !a.expired).map((a) => a.name);
  const prefix = `counterstrikesharp-native-tests-${sha}-`;
  const plugins = names.filter((name) => name.startsWith(prefix));
  if (plugins.length !== 1) return;
  const version = plugins[0].slice(prefix.length);
  if (!/^[a-zA-Z0-9.+-]+$/.test(version) || !names.includes(`counterstrikesharp-linux-${version}`) ||
      !names.includes(`counterstrikesharp-api-${version}`)) return;
  return { id: run.id, version };
}

async function authorize({ github, context, core }) {
  let pr;
  if (context.eventName === 'schedule') {
    if (context.ref !== 'refs/heads/main') throw new Error('Scheduled smoke tests must run on main');
  } else {
    const pullNumber = requestPullNumber(context);
    if (!pullNumber) return;
    if (!await isMaintainerRequest({ github, context })) {
      core.info('Ignoring smoke-test request: maintain/admin permission required.');
      return;
    }
    pr = (await github.rest.pulls.get({ ...context.repo, pull_number: pullNumber })).data;
    if (pr.state !== 'open') return;
    if (!/^[a-f0-9]{40}$/.test(pr.head.sha)) throw new Error('Invalid PR head SHA');
    const details_url = runUrl(context);
    const summary = `Looking up Build & Publish artifacts for PR head ${pr.head.sha}.\n\n[Workflow run](${details_url})`;
    const { data: check } = await github.rest.checks.create({
      ...context.repo,
      name: checkName,
      head_sha: pr.head.sha,
      status: 'in_progress',
      details_url,
      output: { title: 'Preparing smoke test', summary },
    });
    const { data: reply } = await github.rest.issues.createComment({
      ...context.repo, issue_number: pullNumber, body: `### ${checkName}\n\n${summary}`,
    });
    core.setOutput('head_sha', pr.head.sha);
    core.setOutput('check_id', check.id);
    core.setOutput('comment_id', reply.id);
  }

  core.setOutput('approved', 'true');
  const sha = pr ? pr.merge_commit_sha : context.sha;
  if (!/^[a-f0-9]{40}$/.test(sha)) return core.setFailed('No merge commit is available for this PR.');
  core.setOutput('sha', sha);
  const build = await findBuild({ github, context }, pr, sha);
  if (!build) return core.setFailed(`No successful Build & Publish run with all three artifacts for ${sha}.`);
  core.info(`Using Build & Publish run ${build.id} for ${sha} (${build.version}).`);
  core.setOutput('build_id', build.id);
  core.setOutput('version', build.version);
}

function readJson(path) {
  // Artifacts and server files are untrusted data, never code or Markdown.
  if (fs.statSync(path).size > 10 * 1024 * 1024) throw new Error('Report too large');
  return JSON.parse(fs.readFileSync(path, 'utf8'));
}

function resultSummary(report) {
  const keys = ['total', 'passed', 'failed', 'skipped'];
  if (!keys.every((key) => Number.isSafeInteger(report[key]) && report[key] >= 0) ||
      report.total !== report.passed + report.failed + report.skipped ||
      !Array.isArray(report.errors) || !Array.isArray(report.tests) || report.tests.length !== report.total ||
      ['passed', 'failed', 'skipped'].some((outcome) => report.tests.filter((test) => test?.outcome === outcome).length !== report[outcome])) {
    throw new Error('Invalid test report');
  }
  return {
    success: report.passed > 0 && report.failed === 0 && report.errors.length === 0,
    text: `${report.total} native tests: **${report.passed} passed**, **${report.failed} failed**, **${report.skipped} skipped**.\n\n` +
      `Runner/cleanup errors: ${report.errors.length}. Benchmarks excluded.`,
  };
}

function versionSummary(version) {
  // Only render bounded, validated values. Raw steam.inf is also an artifact.
  const patterns = {
    PatchVersion: /^\d+(\.\d+)+$/,
    ServerVersion: /^\d+$/,
    ClientVersion: /^\d+$/,
    SourceRevision: /^\d+$/,
    VersionDate: /^[a-zA-Z0-9 ,/-]+$/,
    VersionTime: /^[0-9:]+$/,
  };
  if (!Object.entries(patterns).every(([key, pattern]) =>
    typeof version[key] === 'string' && version[key].length <= 100 && pattern.test(version[key]))) {
    throw new Error('Invalid CS2 version');
  }
  return `**CS2:** ${version.PatchVersion} (server ${version.ServerVersion}, client ${version.ClientVersion})\n\n` +
    `**Source revision:** ${version.SourceRevision} — ${version.VersionDate} ${version.VersionTime}`;
}

async function report({ github, context, core }) {
  const env = process.env;
  let success = Boolean(env.BUILD_ID) && env.SMOKE_RESULT === 'success';
  let text = '';
  try {
    const report = readJson('smoke-results/smoke-results.json');
    if (report.testedCommit !== env.TESTED_SHA) throw new Error('Unexpected tested commit');
    const result = resultSummary(report);
    success = success && result.success;
    text += result.text;
  } catch {
    success = false;
    text += 'No valid, complete native test report was received. See the workflow logs for build, deployment, or timeout errors.';
  }
  try {
    text += `\n\n${versionSummary(readJson('smoke-results/server-version.json'))}`;
  } catch {
    success = false;
    text += '\n\nCS2 version unavailable (the server may not have reached the test stage).';
  }
  const conclusion = success ? 'success' : env.SMOKE_RESULT === 'cancelled' ? 'cancelled' : 'failure';
  const title = `${checkName}: ${conclusion === 'success' ? 'passed' : conclusion}`;
  let summary = env.BUILD_ID
    ? `**Tested commit:** ${env.TESTED_SHA}\n\n${text}\n\n[Build & Publish and unit tests](${runUrl(context, env.BUILD_ID)})`
    : 'No matching Build & Publish artifacts. Wait for a successful build of the current commit and retry.';
  summary += `\n\n[Smoke test logs and artifacts](${runUrl(context)})`;
  if (context.eventName !== 'schedule') {
    const { data: pr } = await github.rest.pulls.get({ ...context.repo, pull_number: requestPullNumber(context) });
    summary = `**PR head:** ${env.HEAD_SHA}\n\n${summary}`;
    if (pr.head.sha !== env.HEAD_SHA || (env.TESTED_SHA && pr.merge_commit_sha !== env.TESTED_SHA)) {
      summary += '\n\nThe PR or its base has changed. Request another `/smoke-test` for the latest merge.';
    }
    await github.rest.checks.update({
      ...context.repo,
      check_run_id: Number(env.CHECK_ID),
      status: 'completed',
      conclusion,
      completed_at: new Date().toISOString(),
      output: { title, summary },
    });
    await github.rest.issues.updateComment({
      ...context.repo, comment_id: Number(env.COMMENT_ID), body: `### ${title}\n\n${summary}`,
    });
  }
  await core.summary.addRaw(`### ${title}\n\n${summary}`).write();
  if (!success && env.SMOKE_RESULT === 'success') core.setFailed('Invalid or unsuccessful smoke test report.');
}

module.exports = { authorize, isMaintainerRequest, report, resultSummary, versionSummary };
