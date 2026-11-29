import { parentPort, workerData } from 'node:worker_threads';
import { registerHooks, createRequire } from 'node:module';
import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { createGovernedDispatcher } from './dispatcher.mjs';
import { CredentialGuard, digest, fail, requestPathDisposition } from './policy.mjs';
import { installNodeHttpHooks } from './node-http.mjs';
import { bindRunnerHttp } from './runner-http.mjs';
import { loadConformancePin } from '../run-official-conformance.mjs';

const { installationRoot, config, scenarioId, intention, token, sharedCounters, manifest, mode, caPem } = workerData;
const guard = new CredentialGuard(token ? [token, `Bearer ${token}`] : []);
let dispatcher;
let nodeHttpHooks;

async function main() {
  const pin = await loadConformancePin();
  const inventory = [
    ...pin.requirementSet.requiredServerScenarios,
    ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)
  ];
  if (mode !== 'readiness' && !inventory.includes(scenarioId)) throw fail('unsupported-scenario');
  const disposition = mode === 'readiness' ? {} :
    requestPathDisposition(manifest, config, scenarioId, intention, !!token);
  if (disposition.blocked) throw fail(disposition.blocked);
  const bundlePath = join(installationRoot, 'node_modules/@modelcontextprotocol/conformance/dist/index.js');
  const bundleUrl = pathToFileURL(bundlePath).href;
  const source = await readFile(bundlePath, 'utf8');
  if (digest(source) !== manifest.upstreamBundleSha256) throw fail('runner-bundle-mismatch');
  const marker = manifest.entrypoint.cutBefore;
  const offset = source.indexOf(marker);
  if (offset < 0 || source.indexOf(marker, offset + 1) >= 0 ||
      manifest.entrypoint.exportBinding !== 'Rc') throw fail('runner-entrypoint-mismatch');
  // Keep scenario/assertion bytes intact: remove the CLI bootstrap and redirect
  // only this verified bundle's HTTP import to the declared target-scheme adapter.
  const hook = registerHooks({
    resolve(specifier, context, nextResolve) {
      if (context.parentURL === bundleUrl && Object.hasOwn(manifest.entrypoint.moduleOverrides, specifier)) {
        return { url: new URL('./runner-http.mjs', import.meta.url).href, shortCircuit: true };
      }
      return nextResolve(specifier, context);
    },
    load(url, context, nextLoad) {
      if (url !== bundleUrl) return nextLoad(url, context);
      return {
        format: 'module',
        shortCircuit: true,
        source: `${source.slice(0, offset)}\nexport { Rc as runServerConformanceTest, ic as getClientScenario };\n`
      };
    }
  });
  let upstream;
  try { upstream = await import(bundleUrl); } finally { hook.deregister(); }
  if (mode === 'readiness') {
    const prerequisites = config.scenarioAuth.map(({ scenarioId: id }) => {
      const scenario = upstream.getClientScenario(id);
      if (!scenario) throw fail('runner-inventory-mismatch');
      return { scenarioId: id, description: scenario.description, source: scenario.source };
    });
    const json = JSON.stringify(prerequisites);
    if (Buffer.byteLength(json) > config.limits.maxEvidenceBytes) throw fail('evidence-limit');
    parentPort.postMessage({ prerequisitesJson: json });
    return;
  }
  const require = createRequire(join(installationRoot, 'package.json'));
  const { setGlobalDispatcher } = require('undici');
  dispatcher = await createGovernedDispatcher({
    installationRoot, config, intention, token, guard, counters: new Int32Array(sharedCounters),
    allowHostOverride: disposition.allowHostOverride, caPem
  });
  if (disposition.nodeHttp) {
    nodeHttpHooks = installNodeHttpHooks(dispatcher.boundary, manifest);
    bindRunnerHttp(dispatcher.boundary);
  }
  // Supported Undici dispatcher configuration is isolated to this worker:
  // native fetch, SDK fetch and Undici request share it. No global-fetch patch.
  setGlobalDispatcher(dispatcher);
  // The coordinator records admission before acknowledging. A cancellation can
  // never label an already-invoked scenario "notStarted".
  const admission = new Promise((resolvePromise, rejectPromise) => {
    parentPort.once('message', message => {
      if (message?.event === 'startScenario') resolvePromise();
      else rejectPromise(fail('worker-protocol-failed'));
    });
  });
  parentPort.postMessage({ event: 'readyForScenario' });
  await admission;
  const result = await upstream.runServerConformanceTest(
    config.target, scenarioId, undefined, pin.requirementSet.revision, true, config.limits.scenarioTimeoutMs
  );
  if (dispatcher.violation) throw fail(dispatcher.violation);
  if (disposition.allowHostOverride && !dispatcher.boundary.positiveControlAccepted) {
    throw fail('dns-positive-control-unavailable');
  }
  if (!Array.isArray(result.checks) || result.checks.length > 8192) throw fail('invalid-upstream-checks');
  const checksJson = JSON.stringify(result.checks, null, 2);
  if (Buffer.byteLength(checksJson) > config.limits.maxEvidenceBytes) throw fail('evidence-limit');
  guard.check(checksJson);
  parentPort.postMessage({ checksJson, prerequisiteDebt: dispatcher.boundary.prerequisiteDebt });
}

try { await main(); }
catch (error) {
  const codes = new Set([
    'runner-bundle-mismatch', 'runner-entrypoint-mismatch', 'runner-inventory-mismatch',
    'address-denied', 'credential-reflection', 'request-target-denied', 'host-header-denied',
    'redirect-denied', 'response-limit', 'request-limit', 'concurrency-limit',
    'contradictory-auth-intention', 'unsupported-credential-header', 'ambiguous-authorization',
    'credential-unavailable', 'invalid-upstream-checks', 'evidence-limit', 'unsupported-scenario',
    'unsupported-content-encoding', 'dns-authentication-required', 'dns-positive-control-unavailable',
    'dns-requires-credential-free-omit', 'dns-requires-loopback-target',
    'upstream-raw-ipv6-host', 'raw-http-runtime-unqualified', 'tls-validation-failed',
    'unsupported-node-http-agent', 'raw-http-header-adaptation-failed', 'request-timeout',
    'unsupported-runner-http-options', 'runner-http-not-bound'
  ]);
  parentPort.postMessage({ blocked: codes.has(error.code) ? error.code : 'worker-failed' });
} finally {
  nodeHttpHooks?.close();
  if (dispatcher) await dispatcher.destroy();
  parentPort.close();
}
