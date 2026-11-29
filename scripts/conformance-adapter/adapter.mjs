import { Worker } from 'node:worker_threads';
import { randomUUID } from 'node:crypto';
import { constants } from 'node:fs';
import { open, readFile } from 'node:fs/promises';
import { finished } from 'node:stream/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { CredentialGuard, digest, fail, requestPathDisposition, resolveCredential, validateConfig } from './policy.mjs';
import { loadCaCertificate } from './ca-certificate.mjs';

const DIRECTORY = dirname(fileURLToPath(import.meta.url));
const MANIFEST_PATH = join(DIRECTORY, 'manifest.json');
const LOCK_PATH = resolve(DIRECTORY, '../official-conformance-package-lock.json');
export const WORKER_PATH = join(DIRECTORY, 'worker.mjs');

function classifyPrerequisite(scenarioId) {
  if (scenarioId === 'input-required-result-unsupported-methods') {
    return { classification: 'generic', sourcePath: 'src/scenarios/server/input-required-result.ts' };
  }
  if (['server-stateless', 'json-schema-2020-12', 'completion-complete'].includes(scenarioId)) {
    const file = scenarioId === 'server-stateless' ? 'stateless' :
      scenarioId === 'completion-complete' ? 'utils' : scenarioId;
    return { classification: 'fixture-dependent', sourcePath: `src/scenarios/server/${file}.ts` };
  }
  if (scenarioId === 'caching' || scenarioId === 'server-sse-multiple-streams') {
    const file = scenarioId === 'caching' ? 'caching' : 'sse-multiple-streams';
    return { classification: 'capability-conditional', sourcePath: `src/scenarios/server/${file}.ts` };
  }
  if (['tools-list', 'resources-list', 'prompts-list'].includes(scenarioId)) {
    return { classification: 'capability-conditional', sourcePath: `src/scenarios/server/${scenarioId.split('-')[0]}.ts` };
  }
  if (scenarioId.startsWith('tools-call-') || scenarioId.startsWith('prompts-get-') ||
      scenarioId.startsWith('resources-read-') || scenarioId === 'resources-templates-read' ||
      scenarioId.startsWith('input-required-result-')) {
    const file = scenarioId.startsWith('input-required-result-') ? 'input-required-result' : scenarioId.split('-')[0];
    return { classification: 'fixture-dependent', sourcePath: `src/scenarios/server/${file}.ts` };
  }
  // Unresolved is deliberately not "generic" or normative not-applicable.
  return { classification: 'unresolved', sourcePath: null };
}

export async function loadAdapterDescriptor(pin) {
  const manifestBytes = await readFile(MANIFEST_PATH);
  const manifest = JSON.parse(manifestBytes);
  if (manifest.upstreamSourceCommit !== pin.sourceCommit ||
      manifest.requirementSetSha256 !== pin.requirementSet.sha256) throw fail('adapter-pin-mismatch');
  const hashes = [];
  for (const file of manifest.codeFiles) {
    hashes.push({ path: file, sha256: digest(await readFile(resolve(DIRECTORY, file))) });
  }
  return {
    manifest,
    descriptor: {
      id: manifest.id,
      revision: manifest.revision,
      codeSha256: digest(JSON.stringify(hashes)),
      dependencyLockSha256: digest(await readFile(LOCK_PATH)),
      manifestSha256: digest(manifestBytes),
      execution: manifest.execution
    }
  };
}

export async function readAdapterConfig(path, pin) {
  const file = await open(path, constants.O_RDONLY | constants.O_NONBLOCK | constants.O_NOFOLLOW);
  const buffer = Buffer.alloc(64 * 1024 + 1);
  let length = 0;
  try {
    if (!(await file.stat()).isFile()) throw fail('invalid-adapter-config');
    while (length < buffer.length) {
      const { bytesRead } = await file.read(buffer, length, buffer.length - length);
      if (bytesRead === 0) break;
      length += bytesRead;
    }
  } finally { await file.close(); }
  if (length > 64 * 1024) throw fail('adapter-config-limit');
  let config;
  try { config = JSON.parse(buffer.subarray(0, length)); } catch { throw fail('invalid-adapter-config'); }
  return validateConfig(config, pin);
}

export async function runScenarioWorker({ installationRoot, config, scenarioId, intention, token, manifest,
  sharedCounters, signal, timeoutMs = config.limits.scenarioTimeoutMs, mode = 'run', caPem }) {
  if (mode !== 'readiness' && caPem === undefined) {
    try { caPem = (await loadCaCertificate(config))?.pem; }
    catch (error) { return { blocked: error.code ?? 'ca-certificate-unavailable', executionState: 'notStarted' }; }
  }
  return new Promise(resolvePromise => {
    if (signal?.aborted) { resolvePromise({ blocked: 'cancelled', executionState: 'notStarted' }); return; }
    const worker = new Worker(WORKER_PATH, {
      workerData: { installationRoot, config, scenarioId, intention, token, manifest, sharedCounters, mode, caPem },
      stdout: true, stderr: true, env: {}, execArgv: [],
      resourceLimits: { maxOldGenerationSizeMb: 128, maxYoungGenerationSizeMb: 32, stackSizeMb: 4 }
    });
    const guard = new CredentialGuard(token ? [token, `Bearer ${token}`] : []);
    const counters = new Int32Array(sharedCounters);
    let result;
    let failure;
    let finishing = false;
    let scenarioAdmitted = false;
    let timer;
    const finish = async blocked => {
      if (blocked) failure ??= blocked;
      if (finishing) return;
      finishing = true;
      clearTimeout(timer);
      signal?.removeEventListener('abort', cancel);
      await worker.terminate();
      resolvePromise(failure || !result
        ? { blocked: failure ?? 'worker-failed', executionState: scenarioAdmitted ? 'partial' : 'notStarted' }
        : result);
    };
    const cancel = () => { void finish('cancelled'); };
    signal?.addEventListener('abort', cancel, { once: true });
    timer = setTimeout(() => { void finish('timedOut'); }, timeoutMs);
    for (const stream of [worker.stdout, worker.stderr]) {
      const check = guard.stream();
      stream.on('data', chunk => {
        try {
          check(chunk);
          if (Atomics.add(counters, 2, chunk.length) + chunk.length > config.limits.maxOutputBytes) {
            throw fail('output-limit');
          }
        } catch (error) { void finish(error.code); }
      });
    }
    worker.once('error', () => { void finish('worker-failed'); });
    worker.once('exit', async code => {
      try { await Promise.all([finished(worker.stdout), finished(worker.stderr)]); }
      catch { failure ??= 'worker-output-failed'; }
      void finish(code !== 0 && !finishing ? 'worker-failed' : undefined);
    });
    worker.on('message', message => {
      if (finishing) return;
      if (message?.event === 'readyForScenario') {
        if (mode === 'readiness' || scenarioAdmitted) { void finish('worker-protocol-failed'); return; }
        scenarioAdmitted = true;
        worker.postMessage({ event: 'startScenario' });
        return;
      }
      if (message?.checksJson !== undefined && !scenarioAdmitted) {
        void finish('worker-protocol-failed');
        return;
      }
      const json = message.checksJson ?? message.prerequisitesJson;
      if (json !== undefined) {
        try {
          if (typeof json !== 'string' || Buffer.byteLength(json) > config.limits.maxEvidenceBytes) {
            throw fail('evidence-limit');
          }
          guard.check(json);
          const parsed = JSON.parse(json);
          if (!Array.isArray(parsed)) throw fail('invalid-upstream-checks');
        } catch (error) { void finish(error.code ?? 'invalid-upstream-checks'); return; }
      }
      result = message;
      // Let stdout/stderr drain before the exit handler accepts any evidence.
      if (message.blocked) failure = message.blocked;
    });
  });
}

export async function runAdaptedConformance({ installationRoot, config: inputConfig, pin, signal,
  environment = process.env, readinessOnly = false }) {
  const config = validateConfig(inputConfig, pin);
  const token = readinessOnly ? undefined : resolveCredential(config, environment);
  const ca = readinessOnly ? undefined : await loadCaCertificate(config);
  const guard = new CredentialGuard(token ? [token, `Bearer ${token}`] : []);
  guard.check(JSON.stringify(config));
  const { manifest, descriptor: identity } = await loadAdapterDescriptor(pin);
  const descriptor = { ...identity, validationId: config.validationId ?? randomUUID() };
  const sharedCounters = new SharedArrayBuffer(Int32Array.BYTES_PER_ELEMENT * 3);
  const startedAt = new Date();
  const deadline = startedAt.valueOf() + config.limits.runTimeoutMs;
  const scenarios = [];
  const blockedScenarios = [];
  let evidenceBytes = 0;
  let state = 'completed';
  let exitCode = 0;
  const unsupported = new Map(config.scenarioAuth.flatMap(({ scenarioId, intention }) => {
    const disposition = requestPathDisposition(manifest, config, scenarioId, intention, intention === 'credential' && !!token);
    return disposition.blocked ? [[scenarioId, disposition.blocked]] : [];
  }));
  const readiness = await runScenarioWorker({
    installationRoot, config, token, manifest, sharedCounters, signal, mode: 'readiness',
    timeoutMs: Math.min(config.limits.scenarioTimeoutMs, Math.max(1, deadline - Date.now()))
  });
  const prerequisites = readiness.prerequisitesJson ? JSON.parse(readiness.prerequisitesJson).map(item => ({
    ...item,
    ...classifyPrerequisite(item.scenarioId),
    authority: `https://github.com/modelcontextprotocol/conformance/tree/${pin.sourceCommit}/src/scenarios/server`
  })) : [];
  if (readinessOnly) {
    return {
      documentType: 'mcpval.official-conformance-adapter-readiness',
      documentSchemaVersion: '1.0.0',
      targetContacted: false,
      adapter: descriptor,
      requirementSet: { revision: pin.requirementSet.revision, sha256: pin.requirementSet.sha256 },
      prerequisites,
      unsupportedScenarios: [...unsupported].map(([scenarioId, reason]) => ({ scenarioId, reason, executionState: 'notStarted' })),
      state: readiness.blocked ? 'failed' : 'completed',
      exitCode: readiness.blocked ? 1 : 0,
      reason: readiness.blocked ?? null
    };
  }
  for (const { scenarioId, intention } of config.scenarioAuth) {
    let result;
    if (signal?.aborted) result = { blocked: 'cancelled', executionState: 'notStarted' };
    else if (Date.now() >= deadline) result = { blocked: 'timedOut', executionState: 'notStarted' };
    else if (readiness.blocked) result = readiness;
    else if (unsupported.has(scenarioId)) result = { blocked: unsupported.get(scenarioId), executionState: 'notStarted' };
    else result = await runScenarioWorker({
      installationRoot, config, scenarioId, intention, token: intention === 'credential' ? token : undefined,
      manifest, sharedCounters, signal, caPem: ca?.pem,
      timeoutMs: Math.min(config.limits.scenarioTimeoutMs, Math.max(1, deadline - Date.now()))
    });
    if (result.blocked) {
      blockedScenarios.push({ scenarioId, reason: result.blocked, executionState: result.executionState });
      state = result.blocked === 'cancelled' ? 'cancelled' :
        result.blocked === 'timedOut' && state !== 'cancelled' ? 'timedOut' :
          state === 'completed' ? 'failed' : state;
      exitCode = 1;
      continue;
    }
    const raw = Buffer.from(result.checksJson);
    evidenceBytes += raw.length;
    if (evidenceBytes > config.limits.maxEvidenceBytes) {
      blockedScenarios.push({ scenarioId, reason: 'evidence-limit', executionState: 'partial' });
      state = 'failed';
      exitCode = 1;
      continue;
    }
    guard.check(raw);
    const checks = JSON.parse(result.checksJson);
    if (result.prerequisiteDebt) {
      blockedScenarios.push({ scenarioId, reason: result.prerequisiteDebt, executionState: 'partial' });
      state = 'failed';
      exitCode = 1;
    }
    const classification = pin.requirementSet.notScoredServerScenarios.find(item => item.scenarioId === scenarioId);
    if (!checks.length) { state = 'failed'; exitCode = 1; }
    if (!classification && checks.some(check => check.status === 'FAILURE')) exitCode = 1;
    scenarios.push({
      scenarioId,
      extensionId: classification?.extensionId ?? null,
      scoringDisposition: classification ? 'notScored' : 'required',
      notScoredReason: classification?.reason ?? null,
      checksSha256: digest(raw),
      checksBase64: raw.toString('base64'),
      checkCount: checks.length
    });
  }
  return {
    startedAt, endedAt: new Date(), scenarios, state, exitCode, caCertificateSha256: ca?.sha256,
    adapter: {
      ...descriptor,
      scenarioAuth: config.scenarioAuth,
      blockedScenarios,
      prerequisites,
      limits: config.limits,
      observed: {
        requests: Atomics.load(new Int32Array(sharedCounters), 0),
        responseBytes: Atomics.load(new Int32Array(sharedCounters), 1),
        outputBytes: Atomics.load(new Int32Array(sharedCounters), 2)
      }
    }
  };
}
