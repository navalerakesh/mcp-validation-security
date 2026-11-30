import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { once } from 'node:events';
import { copyFile, mkdtemp, mkdir, readFile, readdir, realpath, rm, symlink, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { basename, dirname, join, win32 } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import test from 'node:test';
import {
  buildEvidenceDocument,
  collectOfficialScenarios,
  loadConformancePin,
  npmCliCandidates,
  parseArguments,
  resolveNpmCli,
  spawnNpm,
  verifyDependencyLock
} from '../run-official-conformance.mjs';

const timestamp = '2026-11-05T12-00-00-000Z';
const execute = promisify(execFile);
const companionPath = fileURLToPath(new URL('../run-official-conformance.mjs', import.meta.url));

test('qualified runtime completes actual pinned package setup and target-free readiness', {
  skip: process.env.MCPVAL_TEST_CONFORMANCE_SETUP !== 'true',
  timeout: 180000
}, async t => {
  assert.equal(process.versions.node, '24.19.0', 'This qualification receipt targets exact Node 24.19.0.');
  const root = join(await fixture(t), 'approved setup with spaces');
  await mkdir(root);
  const requests = [];
  const server = createServer((request, response) => { requests.push(request.url); response.end(); });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); });
  const pin = await loadConformancePin();
  const configuration = {
    target: `http://127.0.0.1:${server.address().port}/mcp`, allowHttp: true, allowPrivateAddresses: true,
    scenarioAuth: [...pin.requirementSet.requiredServerScenarios,
      ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)]
      .map(scenarioId => ({ scenarioId, intention: 'omit' }))
  };
  const input = join(root, 'config.json'), output = join(root, 'readiness.json');
  await writeFile(input, JSON.stringify(configuration));
  await execute(process.execPath, [companionPath, '--adapter-config', input, '--adapter-readiness', '--output', output], {
    cwd: root, timeout: 150000, maxBuffer: 1024 * 1024,
    env: { PATH: process.env.PATH, SystemRoot: process.env.SystemRoot }
  });
  const readiness = JSON.parse(await readFile(output, 'utf8'));
  assert.equal(readiness.targetContacted, false);
  assert.equal(readiness.state, 'completed');
  assert.equal(readiness.requirementSet.sha256, pin.requirementSet.sha256);
  assert.equal(readiness.prerequisites.length, configuration.scenarioAuth.length);
  assert.deepEqual(requests, []);
  assert.equal((await readdir(root)).some(name => name.startsWith('.mcpval-conformance-')), false);
});

async function fixture(t) {
  const root = await mkdtemp(join(process.cwd(), '.mcpval-conformance-test-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  return root;
}

async function npmDistribution(directory, source = 'console.log("11.0.0");') {
  const root = join(directory, 'node_modules', 'npm');
  await mkdir(join(root, 'bin'), { recursive: true });
  await writeFile(join(root, 'package.json'), JSON.stringify({ name: 'npm', bin: { npm: 'bin/npm-cli.js' } }));
  const cli = join(root, 'bin', 'npm-cli.js');
  await writeFile(cli, source);
  return cli;
}

test('npm resolver uses fixed Windows distribution paths and ignores command/config injection', () => {
  const directory = 'C:\\Program Files\\Node & npm';
  const pathDirectory = 'D:\\Tools with spaces';
  const candidates = npmCliCandidates(win32.join(directory, 'node.exe'), {
    Path: `${pathDirectory};.;relative\\bin`,
    npm_execpath: 'C:\\untrusted\\injected.js --eval malicious',
    npm_config_prefix: 'C:\\untrusted'
  }, 'win32');
  assert.deepEqual(candidates, [directory, pathDirectory].flatMap(value => [
    win32.join(value, 'node_modules', 'npm', 'bin', 'npm-cli.js'),
    win32.join(value, '..', 'lib', 'node_modules', 'npm', 'bin', 'npm-cli.js'),
    win32.join(value, 'npm.cmd')
  ]));
});

test('npm resolver verifies an installed distribution and fails closed on missing or mismatched npm', async t => {
  const root = await fixture(t);
  const executable = join(root, 'node');
  await assert.rejects(resolveNpmCli({ executable, environment: {} }), /entrypoint is unavailable/);
  const cli = await npmDistribution(root);
  assert.equal(await resolveNpmCli({ executable, environment: {} }), await realpath(cli));
  const fallback = join(root, 'fallback');
  await npmDistribution(fallback);
  for (const manifest of [
    { name: 'not-npm', bin: { npm: 'bin/npm-cli.js' } },
    { name: 'npm', bin: { npm: 'bin/other.js' } },
    { name: 'npm', bin: { npm: 'bin/npm-cli.js --eval injected' } },
    {}
  ]) {
    await writeFile(join(dirname(dirname(cli)), 'package.json'), JSON.stringify(manifest));
    await assert.rejects(resolveNpmCli({ executable, environment: { PATH: fallback } }),
      /does not match its distribution/);
  }
  await writeFile(join(dirname(dirname(cli)), 'package.json'), '{');
  await assert.rejects(resolveNpmCli({ executable, environment: {} }), /does not match its distribution/);
});

test('npm resolver follows the existing PATH npm symlink, not an arbitrary wrapper', {
  skip: process.platform === 'win32' ? 'POSIX npm symlink layout; Windows fixed layout tested separately' : false
}, async t => {
  const root = await fixture(t);
  const directory = join(root, 'path-bin');
  await mkdir(directory);
  const cli = await npmDistribution(join(root, 'installation'));
  const launcher = join(directory, 'npm');
  await symlink(cli, launcher);
  const options = { executable: join(root, 'node'), environment: { PATH: directory } };
  assert.equal(await resolveNpmCli(options), await realpath(cli));
  await rm(launcher);
  await writeFile(launcher, '#!/bin/sh\nexit 0\n');
  await assert.rejects(resolveNpmCli(options), /does not match its distribution/);
});

test('installed npm --version runs on the current Node executable without a shell or network', async t => {
  let cli;
  try {
    cli = await resolveNpmCli();
  } catch (error) {
    if (!error.message.includes('entrypoint is unavailable')) throw error;
    t.skip('No installed npm distribution is available.');
    return;
  }
  const result = await spawnNpm(cli, ['--version'], {
    env: { PATH: process.env.PATH, SystemRoot: process.env.SystemRoot, NO_COLOR: '1' }, stdio: 'pipe'
  });
  assert.equal(result.code, 0, result.stderr);
  assert.match(result.stdout.trim(), /^\d+\.\d+\.\d+$/);
});

test('npm JavaScript launch preserves spaces/metacharacters and the admitted runtime', async t => {
  const directory = join(await fixture(t), 'Node space & percent% caret^');
  const cli = await npmDistribution(directory,
    'console.log(JSON.stringify({ executable: process.execPath, args: process.argv.slice(2) }));');
  const resolved = await resolveNpmCli({ executable: join(directory, 'node'), environment: {} });
  const arguments_ = ['--version', 'space value', '& echo injected', '; echo injected', '%PATH%', '$(echo injected)'];
  const result = await spawnNpm(resolved, arguments_, { stdio: 'pipe', shell: true, env: {} });
  assert.equal(result.code, 0, result.stderr);
  assert.deepEqual(JSON.parse(result.stdout), { executable: process.execPath, args: arguments_ });
  assert.equal(resolved, await realpath(cli));
});

test('npm setup propagates cancellation and spawn errors without starting another command', async t => {
  const root = await fixture(t);
  const marker = join(root, 'started');
  const cli = await npmDistribution(root,
    `require('node:fs').writeFileSync(${JSON.stringify(marker)}, 'started'); setInterval(() => {}, 1000);`);
  const beforeStart = new AbortController();
  beforeStart.abort();
  await assert.rejects(spawnNpm(cli, [], { stdio: 'pipe', signal: beforeStart.signal }), /cancelled/);
  await assert.rejects(readFile(marker), { code: 'ENOENT' });
  await assert.rejects(spawnNpm(cli, [], { stdio: 'pipe', cwd: join(root, 'absent') }), { code: 'ENOENT' });
  await assert.rejects(readFile(marker), { code: 'ENOENT' });
  const controller = new AbortController();
  const pending = spawnNpm(cli, [], { stdio: 'pipe', signal: controller.signal });
  try {
    for (let attempt = 0; ; attempt++) {
      try { await readFile(marker); break; } catch (error) {
        if (error.code !== 'ENOENT' || attempt >= 200) throw error;
        await delay(10);
      }
    }
  } finally {
    controller.abort();
  }
  assert.equal((await pending).code, 1);
});

test('owned companion process fails npm setup before contacting its target', async t => {
  const root = await fixture(t);
  const runtime = join(root, 'runtime with spaces & caret^');
  await mkdir(runtime);
  const executable = join(runtime, basename(process.execPath));
  await copyFile(process.execPath, executable);
  // Homebrew's Node executable loads libnode relative to its executable.
  if (process.platform === 'darwin') {
    const libraryDirectory = join(dirname(process.execPath), '..', 'lib');
    for (const name of await readdir(libraryDirectory).catch(error => {
      if (error.code === 'ENOENT') return [];
      throw error;
    })) {
      if (name.startsWith('libnode.') && name.endsWith('.dylib')) {
        await copyFile(join(libraryDirectory, name), join(runtime, name));
      }
    }
  }
  const requests = [];
  const server = createServer((request, response) => { requests.push(request.url); response.end(); });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => new Promise(resolvePromise => server.close(resolvePromise)));
  const target = `http://127.0.0.1:${server.address().port}/mcp`;
  const output = join(root, 'evidence.json');
  const configPath = join(root, 'adapter-config.json');
  const pin = await loadConformancePin();
  await writeFile(configPath, JSON.stringify({
    target, allowHttp: true, allowPrivateAddresses: true,
    scenarioAuth: [...pin.requirementSet.requiredServerScenarios,
      ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)]
      .map(scenarioId => ({ scenarioId, intention: 'omit' }))
  }));
  const arguments_ = [companionPath, '--adapter-config', configPath, '--output', output];
  const options = { cwd: root, env: { PATH: '', SystemRoot: process.env.SystemRoot }, timeout: 10000 };
  for (const setup of ['missing', 'mismatch', 'pack-error', 'pack-output-bound']) {
    await t.test(setup, async () => {
      if (setup !== 'missing') {
        const cli = await npmDistribution(runtime, setup === 'pack-output-bound'
          ? 'process.stdout.write("x".repeat(1024 * 1024 + 1));'
          : 'process.exit(19);');
        if (setup === 'mismatch') await writeFile(join(dirname(dirname(cli)), 'package.json'), '{"name":"not-npm"}');
      }
      await assert.rejects(execute(executable, arguments_, options), error =>
        error.code === 70 && /no trusted completion evidence/.test(error.stderr));
      assert.deepEqual(requests, []);
      await assert.rejects(readFile(output), { code: 'ENOENT' });
      assert.equal((await readdir(root)).filter(name => name.startsWith('.mcpval-conformance-')).length, 0);
    });
  }
  await t.test('cancelled setup', {
    skip: process.platform === 'win32' ? 'Windows SIGTERM terminates the parent without POSIX signal handlers' : false
  }, async () => {
    const marker = join(root, 'pack-started');
    await npmDistribution(runtime,
      `require('node:fs').writeFileSync(${JSON.stringify(marker)}, 'started'); setInterval(() => {}, 1000);`);
    const child = spawn(executable, arguments_, { ...options, stdio: 'ignore' });
    const closed = once(child, 'close');
    try {
      for (let attempt = 0; ; attempt++) {
        try { await readFile(marker); break; } catch (error) {
          if (error.code !== 'ENOENT' || attempt >= 200) throw error;
          await delay(10);
        }
      }
    } finally {
      child.kill('SIGTERM');
    }
    const [code] = await closed;
    assert.equal(code, 70);
    assert.deepEqual(requests, []);
    await assert.rejects(readFile(output), { code: 'ENOENT' });
    assert.equal((await readdir(root)).filter(name => name.startsWith('.mcpval-conformance-')).length, 0);
  });
});

test('companion rejects unsupported credential options and duplicate targets without echoing values', () => {
  for (const option of ['--token', '--header', '--unknown', '--__proto__']) {
    assert.throws(() => parseArguments([option, 'private-input-canary']), error =>
      /Unsupported companion option/.test(error.message) && !error.message.includes('private-input-canary'));
  }
  assert.throws(() => parseArguments(['--url', 'https://first.invalid/mcp', '--url', 'https://second.invalid/mcp']),
    /Duplicate companion option/);
  assert.deepEqual(parseArguments(['--url', 'https://owned.invalid/mcp', '--output', 'result.json']),
    { url: 'https://owned.invalid/mcp', output: 'result.json' });
});

function check(id) {
  return {
    id,
    name: id,
    description: 'Pinned scenario check',
    status: 'SUCCESS',
    timestamp: '2026-11-05T12:00:00.000Z',
    specReferences: [{ id: 'MCP-1', url: 'https://modelcontextprotocol.io/specification/2026-07-28' }]
  };
}

async function writeScenario(root, scenarioId, suffix = '') {
  const directory = join(root, suffix, `server-${scenarioId}-${timestamp}`);
  await mkdir(directory, { recursive: true });
  await writeFile(join(directory, 'checks.json'), `${JSON.stringify([check(`${scenarioId}-pass`)])}\n`);
}

test('collectOfficialScenarios wraps the complete frozen server set', async () => {
  const pin = await loadConformancePin();
  const root = await mkdtemp(join(process.cwd(), '.mcpval-conformance-test-'));
  try {
    for (const scenarioId of pin.requirementSet.requiredServerScenarios) {
      await writeScenario(root, scenarioId);
    }
    for (const scenario of pin.requirementSet.notScoredServerScenarios) {
      await writeScenario(root, scenario.scenarioId);
    }

    const scenarios = await collectOfficialScenarios(root, pin);
    assert.equal(scenarios.length, 50);
    assert.equal(scenarios.filter(scenario => scenario.scoringDisposition === 'required').length, 37);
    assert.equal(scenarios.filter(scenario => scenario.scoringDisposition === 'notScored').length, 13);
    assert.ok(scenarios.every(scenario => /^[a-f0-9]{64}$/.test(scenario.checksSha256)));
    assert.ok(scenarios.filter(scenario => scenario.scenarioId.startsWith('tasks-'))
      .every(scenario => scenario.extensionId === 'io.modelcontextprotocol/tasks'));

    const document = buildEvidenceDocument({
      pin,
      target: 'https://provider.example.test/mcp',
      startedAt: new Date('2026-11-05T12:00:00Z'),
      endedAt: new Date('2026-11-05T12:01:00Z'),
      exitCode: 0,
      state: 'completed',
      scenarios,
      scenarioTimeoutMs: 30_000
    });
    assert.equal(document.documentType, 'mcpval.official-conformance-evidence');
    assert.equal(document.runner.version, pin.version);
    assert.equal(document.requirementSet.sha256, pin.requirementSet.sha256);
    assert.match(document.target.identitySha256, /^[a-f0-9]{64}$/);
    assert.ok(!JSON.stringify(document.invocation).includes('provider.example.test'));
    assert.ok(document.scenarios.every(scenario => scenario.checkCount === undefined));
    assert.ok(document.scenarios.every(scenario => typeof scenario.checksBase64 === 'string'));
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('collectOfficialScenarios rejects duplicate scenario outputs', async () => {
  const pin = await loadConformancePin();
  const root = await mkdtemp(join(process.cwd(), '.mcpval-conformance-test-'));
  try {
    const scenarioId = pin.requirementSet.requiredServerScenarios[0];
    await writeScenario(root, scenarioId);
    await writeScenario(root, scenarioId, 'copy');

    await assert.rejects(
      collectOfficialScenarios(root, pin),
      /duplicate scenario output/
    );
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('verifyDependencyLock admits only the exact pinned runner', async () => {
  const pin = await loadConformancePin();

  await verifyDependencyLock(pin);
  await assert.rejects(
    verifyDependencyLock({ ...pin, version: 'future-version' }),
    /does not match the trusted runner pin/
  );
});
