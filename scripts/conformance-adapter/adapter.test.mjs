import assert from 'node:assert/strict';
import http, { createServer } from 'node:http';
import https from 'node:https';
import { createServer as createTlsServer, getCACertificates } from 'node:tls';
import { createServer as createTcpServer } from 'node:net';
import { once } from 'node:events';
import { chmod, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { loadConformancePin } from '../run-official-conformance.mjs';
import { loadAdapterDescriptor, runAdaptedConformance, runScenarioWorker } from './adapter.mjs';
import { createGovernedDispatcher } from './dispatcher.mjs';
import { createRequestBoundary } from './boundary.mjs';
import { installNodeHttpHooks } from './node-http.mjs';
import { createTargetHttpModule } from './runner-http.mjs';
import { loadCaCertificate } from './ca-certificate.mjs';
import { CredentialGuard, DEFAULT_LIMITS, validateConfig } from './policy.mjs';

const installationRoot = process.env.MCPVAL_ADAPTER_TEST_INSTALLATION_ROOT ?? dirname(fileURLToPath(import.meta.url));
try {
  const require = createRequire(join(installationRoot, 'package.json'));
  require.resolve('undici');
  await readFile(join(installationRoot, 'node_modules/@modelcontextprotocol/conformance/package.json'));
} catch {
  throw new Error('Adapter tests require the locked runtime. Set MCPVAL_ADAPTER_TEST_INSTALLATION_ROOT as documented in scripts/conformance-adapter/README.md.');
}
const token = 'owned-receiver-token-canary-496752';
const counters = () => new Int32Array(new SharedArrayBuffer(12));

async function receiver(t, handler) {
  const requests = [];
  const server = createServer(async (request, response) => {
    requests.push({ url: request.url, headers: request.headers, method: request.method });
    if (handler) return handler(request, response, requests);
    if (request.headers.authorization !== `Bearer ${token}`) {
      response.writeHead(401).end();
      return;
    }
    if (request.method !== 'POST') { response.writeHead(405).end(); return; }
    let body = '';
    for await (const chunk of request) body += chunk;
    const message = JSON.parse(body);
    if (message.id === undefined) { response.writeHead(202).end(); return; }
    const result = message.method === 'initialize' ? {
      protocolVersion: message.params.protocolVersion, capabilities: { tools: {} },
      serverInfo: { name: 'owned-receiver', version: '1' }
    } : message.method === 'tools/list' ? { resultType: 'complete', ttlMs: 0, cacheScope: 'private', tools: [] } : null;
    response.setHeader('content-type', 'application/json');
    response.end(JSON.stringify({
      jsonrpc: '2.0', id: message.id,
      ...(result ? { result } : { error: { code: -32601, message: 'Method not found' } })
    }));
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(async () => { server.closeAllConnections(); await new Promise(resolvePromise => server.close(resolvePromise)); });
  return { target: `http://127.0.0.1:${server.address().port}/mcp`, requests, server };
}

function config(target, limits = {}) {
  return {
    target, allowHttp: true, allowPrivateAddresses: true,
    limits: { ...DEFAULT_LIMITS, scenarioTimeoutMs: 3000, ...limits }
  };
}

async function governed(t, target, intention = 'credential', limits = {}) {
  const guard = new CredentialGuard([token, `Bearer ${token}`]);
  const dispatcher = await createGovernedDispatcher({
    installationRoot, config: config(target, limits), intention, token, guard, counters: counters()
  });
  t.after(() => dispatcher.destroy());
  return dispatcher;
}

test('exact target-bound credential references and complete explicit intentions are required', async () => {
  const pin = await loadConformancePin();
  const target = 'https://owned.example/mcp';
  const scenarioAuth = [
    ...pin.requirementSet.requiredServerScenarios,
    ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)
  ].map(scenarioId => ({ scenarioId, intention: 'credential' }));
  const value = { target, credential: { target, environmentVariable: 'OWNED_TOKEN' }, scenarioAuth };
  assert.equal(validateConfig(value, pin).limits.maxRequests, DEFAULT_LIMITS.maxRequests);
  assert.throws(() => validateConfig({ ...value, credential: { ...value.credential, target: `${target}/other` } }, pin),
    /invalid-credential-reference/);
  assert.throws(() => validateConfig({ ...value, scenarioAuth: scenarioAuth.slice(1) }, pin), /incomplete-auth-intentions/);
  assert.throws(() => validateConfig({ ...value, limits: { maxRequests: 999999999 } }, pin), /invalid-adapter-limit/);
  assert.throws(() => validateConfig({ ...value, token }, pin), /invalid-adapter-config/);
  for (const validationId of ['', 'x'.repeat(129), 'line\nbreak', 42]) {
    assert.throws(() => validateConfig({ ...value, validationId }, pin), /invalid-validation-id/);
  }
});

test('raw fetch gets positive credential; explicit wrong/empty headers and omit/preserve remain deliberate', async t => {
  const owned = await receiver(t, (request, response) =>
    response.writeHead(request.headers.authorization === `Bearer ${token}` ? 204 : 401).end());
  for (const [intention, explicit, expected] of [
    ['credential', undefined, `Bearer ${token}`],
    ['credential', 'Bearer deliberately-wrong-token', 'Bearer deliberately-wrong-token'],
    ['credential', '', ''],
    ['omit', undefined, undefined],
    ['preserve', undefined, undefined]
  ]) {
    const dispatcher = await governed(t, owned.target, intention);
    const response = await fetch(owned.target, {
      dispatcher, headers: explicit === undefined ? {} : { Authorization: explicit }
    });
    assert.equal(response.status, expected === `Bearer ${token}` ? 204 : 401);
    assert.equal(owned.requests.at(-1).headers.authorization, expected);
  }
  const dispatcher = await governed(t, owned.target, 'omit');
  await assert.rejects(fetch(owned.target, { dispatcher, headers: { Authorization: 'wrong' } }));
  assert.equal(dispatcher.violation, 'contradictory-auth-intention');
  assert.equal(owned.requests.length, 5);
});

test('wrong route, other origin, Host override and redirects never reach a secondary target', async t => {
  const owned = await receiver(t, (_request, response) =>
    response.writeHead(302, { location: '/other' }).end());
  const dispatcher = await governed(t, owned.target);
  for (const url of [`${owned.target}/other`, owned.target.replace('127.0.0.1', 'localhost')]) {
    await assert.rejects(fetch(url, { dispatcher }));
  }
  // Raw Undici dispatch is necessary to test Host because native fetch normalizes it.
  await assert.rejects(new Promise((resolvePromise, rejectPromise) => dispatcher.dispatch({
    origin: new URL(owned.target).origin, path: '/mcp', method: 'GET',
    headers: ['Host', 'other.example']
  }, { onConnect() {}, onHeaders: resolvePromise, onData() {}, onComplete() {}, onError: rejectPromise })));
  assert.equal(owned.requests.length, 0);
  const redirectDispatcher = await governed(t, owned.target);
  await assert.rejects(fetch(owned.target, { dispatcher: redirectDispatcher }));
  assert.equal(redirectDispatcher.violation, 'redirect-denied');
  assert.equal(owned.requests.length, 1);
});

test('private addresses need explicit admission and response/request/concurrency budgets fail closed', async t => {
  const owned = await receiver(t, (_request, response) => response.end('x'.repeat(512)));
  await assert.rejects(createGovernedDispatcher({
    installationRoot, config: { ...config(owned.target), allowPrivateAddresses: false },
    intention: 'credential', token, guard: new CredentialGuard([token]), counters: counters()
  }), /address-denied/);
  const dispatcher = await governed(t, owned.target, 'credential', { maxResponseBytes: 256 });
  await assert.rejects(async () => (await fetch(owned.target, { dispatcher })).text());
  assert.equal(dispatcher.violation, 'response-limit');
  const requestLimited = await governed(t, owned.target, 'credential', { maxRequests: 1 });
  await (await fetch(owned.target, { dispatcher: requestLimited })).text();
  await assert.rejects(fetch(owned.target, { dispatcher: requestLimited }));
  assert.equal(requestLimited.violation, 'request-limit');
  const hanging = await receiver(t, () => {});
  const concurrent = await governed(t, hanging.target, 'credential', { maxConcurrency: 1 });
  const controller = new AbortController();
  const arrival = once(hanging.server, 'request');
  const first = fetch(hanging.target, { dispatcher: concurrent, signal: controller.signal }).catch(() => {});
  await arrival;
  await assert.rejects(fetch(hanging.target, { dispatcher: concurrent }));
  assert.equal(concurrent.violation, 'concurrency-limit');
  controller.abort();
  await first;
});

test('known credential reflections split across chunks and supported encodings are rejected', async t => {
  const guard = new CredentialGuard([token]);
  for (const value of [token, encodeURIComponent(token), Buffer.from(token).toString('base64')]) {
    const check = guard.stream();
    check(value.slice(0, 7));
    assert.throws(() => check(value.slice(7)), /credential-reflection/);
  }
  const owned = await receiver(t, (_request, response) => {
    response.write(token.slice(0, 9));
    setTimeout(() => response.end(token.slice(9)), 10);
  });
  const dispatcher = await governed(t, owned.target);
  await assert.rejects(async () => (await fetch(owned.target, { dispatcher })).text());
  assert.equal(dispatcher.violation, 'credential-reflection');
  const headers = await receiver(t, (_request, response) => response.setHeader('x-echo', token).end());
  const headerDispatcher = await governed(t, headers.target);
  await assert.rejects(fetch(headers.target, { dispatcher: headerDispatcher }));
  assert.equal(headerDispatcher.violation, 'credential-reflection');
  const compressed = await receiver(t, (_request, response) => response.setHeader('content-encoding', 'gzip').end('data'));
  const compressedDispatcher = await governed(t, compressed.target);
  await assert.rejects(fetch(compressed.target, { dispatcher: compressedDispatcher }));
  assert.equal(compressedDispatcher.violation, 'unsupported-content-encoding');
});

async function worker(owned, extra = {}) {
  const pin = await loadConformancePin();
  const { manifest } = await loadAdapterDescriptor(pin);
  return runScenarioWorker({
    installationRoot, config: config(owned.target), scenarioId: 'tools-list',
    intention: 'credential', token, manifest, sharedCounters: counters().buffer, ...extra
  });
}

test('pinned modern connections and raw fetch scenarios execute through isolated authenticated workers', async t => {
  const owned = await receiver(t);
  for (const scenarioId of ['tools-list', 'server-stateless']) {
    const result = await worker(owned, { scenarioId });
    assert.equal(result.blocked, undefined, JSON.stringify(result));
    const checks = JSON.parse(result.checksJson);
    assert.ok(checks.length > 0);
    assert.ok(checks.every(check => check.id && check.status));
    assert.ok(!result.checksJson.includes(token));
  }
  assert.ok(owned.requests.length > 1);
  assert.ok(owned.requests.every(request => request.headers.authorization === `Bearer ${token}`));
});

test('old-introduced tools-list uses pinned modern wire, modern order assertions and strict modern schemas', async t => {
  const pin = await loadConformancePin();
  for (const behavior of ['stable', 'reordered', 'missing-result-type']) {
    const messages = [];
    const owned = await receiver(t, async (request, response) => {
      let text = '';
      for await (const chunk of request) text += chunk;
      const message = JSON.parse(text);
      messages.push({ message, headers: request.headers });
      const tools = ['alpha', 'beta'].map(name => ({
        name, description: `Owned ${name} fixture`, inputSchema: { type: 'object', properties: {} }
      }));
      if (behavior === 'reordered' && messages.length === 2) tools.reverse();
      response.setHeader('content-type', 'application/json');
      response.end(JSON.stringify({ jsonrpc: '2.0', id: message.id, result: {
        ...(behavior === 'missing-result-type' ? {} : { resultType: 'complete' }),
        ttlMs: 0, cacheScope: 'private', tools
      } }));
    });
    const result = await worker(owned, { scenarioId: 'tools-list' });
    assert.equal(result.blocked, undefined, JSON.stringify(result));
    assert.equal(messages.length, 3, 'The modern order assertion must take all three snapshots.');
    for (const { message, headers } of messages) {
      assert.equal(message.method, 'tools/list', 'No legacy initialize/initialized handshake is permitted.');
      assert.equal(message.params?._meta?.['io.modelcontextprotocol/protocolVersion'], pin.requirementSet.revision);
      assert.equal(headers['mcp-protocol-version'], pin.requirementSet.revision);
      assert.equal(headers['mcp-method'], 'tools/list');
    }
    const checks = JSON.parse(result.checksJson);
    const order = checks.find(check => check.id === 'tools-list-deterministic-order');
    assert.ok(order, 'The assertion introduced in the selected modern revision must execute.');
    assert.equal(order.status, behavior === 'reordered' ? 'WARNING' : 'SUCCESS');
    const wire = checks.find(check => check.id === 'wire-schema-valid');
    assert.ok(wire);
    assert.equal(wire.status, behavior === 'missing-result-type' ? 'FAILURE' : 'SUCCESS', JSON.stringify(wire));
    assert.ok(!checks.some(check => check.id === 'wire-schema-harness-error'));
    if (behavior === 'missing-result-type') assert.match(JSON.stringify(wire.details), /resultType/);
  }
});

test('SDK transport governance remains qualified independently of modern scenario version selection', async t => {
  const owned = await receiver(t);
  const dispatcher = await governed(t, owned.target);
  const require = createRequire(join(installationRoot, 'package.json'));
  const { Client } = require('@modelcontextprotocol/sdk/client/index.js');
  const { StreamableHTTPClientTransport } = require('@modelcontextprotocol/sdk/client/streamableHttp.js');
  const client = new Client({ name: 'owned-sdk-transport-test', version: '1' }, { capabilities: {} });
  const transport = new StreamableHTTPClientTransport(new URL(owned.target), {
    fetch: (input, init) => fetch(input, { ...init, dispatcher })
  });
  try {
    await client.connect(transport);
    assert.deepEqual((await client.listTools()).tools, []);
    assert.ok(owned.requests.length >= 2);
    assert.ok(owned.requests.every(request => request.headers.authorization === `Bearer ${token}`));
  } finally { await client.close(); }
});

test('worker cancellation, bounded output and reflected checks cannot become persisted evidence', async t => {
  const hanging = await receiver(t, () => {});
  const controller = new AbortController();
  const arrival = once(hanging.server, 'request');
  const pending = worker(hanging, { signal: controller.signal, timeoutMs: 2000 });
  const [request] = await arrival;
  const closed = once(request.socket, 'close');
  controller.abort();
  const cancelled = await pending;
  assert.equal(cancelled.blocked, 'cancelled');
  assert.equal(cancelled.executionState, 'partial');
  await closed;
  const beforeStart = new AbortController();
  beforeStart.abort();
  assert.deepEqual(await worker(hanging, { signal: beforeStart.signal }), { blocked: 'cancelled', executionState: 'notStarted' });
  const owned = await receiver(t);
  const limited = await worker(owned, { config: config(owned.target, { maxOutputBytes: 1 }) });
  assert.equal(limited.blocked, 'output-limit');
  assert.equal(limited.checksJson, undefined);
  const reflected = await receiver(t, (_request, response) => response.end(token));
  const rejected = await worker(reflected);
  assert.equal(rejected.blocked, 'credential-reflection');
  assert.equal(rejected.checksJson, undefined);
  const timedOut = await worker(hanging, { timeoutMs: 60 });
  assert.equal(timedOut.blocked, 'timedOut');
  const before = owned.requests.length;
  const { manifest } = await loadAdapterDescriptor(await loadConformancePin());
  assert.equal((await worker(owned, {
    scenarioId: 'http-header-validation',
    manifest: { ...manifest, nodeHttpHooks: { ...manifest.nodeHttpHooks, qualifiedRuntimeVersions: [] } }
  })).blocked, 'raw-http-runtime-unqualified');
  assert.equal((await worker(owned, { scenarioId: 'not-in-pinned-inventory' })).blocked, 'unsupported-scenario');
  assert.equal(owned.requests.length, before);
  const mismatch = await worker(owned, { manifest: { ...manifest, upstreamBundleSha256: '0'.repeat(64) } });
  assert.equal(mismatch.blocked, 'runner-bundle-mismatch');
});

test('readiness preserves source prerequisites without a credential or target request; partial runs retain coverage debt', async t => {
  const owned = await receiver(t);
  const pin = await loadConformancePin();
  const scenarioAuth = [
    ...pin.requirementSet.requiredServerScenarios,
    ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)
  ].map(scenarioId => ({ scenarioId, intention: 'credential' }));
  const input = {
    ...config(owned.target, { runTimeoutMs: 1500 }),
    credential: { target: owned.target, environmentVariable: 'OWNED_RECEIVER_TOKEN' }, scenarioAuth
  };
  const readiness = await runAdaptedConformance({
    installationRoot, config: input, pin, environment: {}, readinessOnly: true
  });
  assert.equal(readiness.state, 'completed');
  assert.equal(readiness.targetContacted, false);
  assert.equal(owned.requests.length, 0);
  assert.equal(readiness.prerequisites.length, 50);
  assert.deepEqual(readiness.unsupportedScenarios, [
    { scenarioId: 'dns-rebinding-protection', reason: 'dns-requires-credential-free-omit', executionState: 'notStarted' }
  ]);
  const fixture = readiness.prerequisites.find(item => item.scenarioId === 'prompts-get-simple');
  assert.equal(fixture.classification, 'fixture-dependent');
  assert.match(fixture.description, /test_simple_prompt/);
  assert.equal(readiness.prerequisites.find(item => item.scenarioId === 'tasks-lifecycle').classification, 'unresolved');
  assert.equal(readiness.prerequisites.find(item => item.scenarioId === 'input-required-result-unsupported-methods').classification, 'generic');
  assert.match(readiness.adapter.validationId, /^[a-f0-9-]{36}$/);
  const secondReadiness = await runAdaptedConformance({
    installationRoot, config: input, pin, environment: {}, readinessOnly: true
  });
  assert.notEqual(secondReadiness.adapter.validationId, readiness.adapter.validationId);
  const result = await runAdaptedConformance({
    installationRoot, config: { ...input, validationId: 'owned-run-123' }, pin, environment: { OWNED_RECEIVER_TOKEN: token }
  });
  assert.notEqual(result.state, 'completed');
  assert.equal(result.scenarios.length + result.adapter.blockedScenarios.length, 50);
  assert.equal(result.adapter.execution, 'adapted');
  assert.equal(result.adapter.validationId, 'owned-run-123');
  assert.match(result.adapter.codeSha256, /^[a-f0-9]{64}$/);
  assert.match(result.adapter.dependencyLockSha256, /^[a-f0-9]{64}$/);
  assert.ok(result.scenarios.every(item => !result.adapter.blockedScenarios.some(blocked => blocked.scenarioId === item.scenarioId)));
  assert.ok(!JSON.stringify(result).includes(token));
  const require = createRequire(join(installationRoot, 'package.json'));
  const Ajv2020 = require('ajv/dist/2020.js').default;
  const schema = JSON.parse(await readFile(new URL('./adapter.schema.json', import.meta.url)));
  const ajv = new Ajv2020({ strict: true });
  const validate = ajv.compile(schema);
  assert.equal(validate(result.adapter), true, JSON.stringify(validate.errors));
  const missingState = structuredClone(result.adapter);
  delete missingState.blockedScenarios[0].executionState;
  assert.equal(validate(missingState), false, 'Every blocked record must carry an explicit execution state.');
  ajv.addSchema(schema, 'adapter.schema.json');
  const readinessSchema = JSON.parse(await readFile(new URL('./readiness.schema.json', import.meta.url)));
  const validateReadiness = ajv.compile(readinessSchema);
  assert.equal(validateReadiness(readiness), true, JSON.stringify(validateReadiness.errors));
});

function rawRequest(target, headers = {}, body = '{}') {
  return new Promise((resolvePromise, rejectPromise) => {
    const url = new URL(target);
    const request = http.request({
      hostname: url.hostname, port: url.port, path: url.pathname, method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body), ...headers }
    }, response => {
      let text = '';
      response.setEncoding('utf8');
      response.on('data', chunk => { text += chunk; });
      response.once('error', rejectPromise);
      response.once('end', () => resolvePromise({ status: response.statusCode, text }));
    });
    request.once('error', rejectPromise);
    request.end(body);
  });
}

async function nodeHooks(t, target, intention = 'credential', limits = {}) {
  const { manifest } = await loadAdapterDescriptor(await loadConformancePin());
  const boundary = await createRequestBoundary({
    installationRoot, config: config(target, limits), intention, token,
    guard: new CredentialGuard([token, `Bearer ${token}`]), counters: counters()
  });
  const hooks = installNodeHttpHooks(boundary, manifest);
  t.after(() => hooks.close());
  return { boundary, hooks };
}

test('Node Agent hooks preserve explicit auth intentions and share aggregate dispatch budgets', async t => {
  const owned = await receiver(t, (request, response) =>
    response.writeHead(request.headers.authorization === `Bearer ${token}` ? 200 : 401).end('{}'));
  for (const [intention, header, expected] of [
    ['credential', undefined, 200],
    ['credential', 'Bearer wrong-test-credential', 401],
    ['credential', '', 401],
    ['omit', undefined, 401],
    ['preserve', undefined, 401]
  ]) {
    const { hooks } = await nodeHooks(t, owned.target, intention);
    assert.equal((await rawRequest(owned.target, header === undefined ? {} : { Authorization: header })).status, expected);
    hooks.close();
  }
  const { boundary } = await nodeHooks(t, owned.target, 'credential', { maxRequests: 2 });
  const dispatcher = await createGovernedDispatcher({ installationRoot, boundary });
  t.after(() => dispatcher.destroy());
  assert.equal((await rawRequest(owned.target)).status, 200);
  await (await fetch(owned.target, { dispatcher })).text();
  await assert.rejects(rawRequest(owned.target), /request-limit/);
  assert.equal(boundary.violation, 'request-limit');
});

test('raw Node headers are wire-identical to the unadapted request except injected Authorization', async t => {
  const wire = [];
  const server = createTcpServer(socket => {
    let bytes = '';
    socket.on('data', chunk => {
      bytes += chunk.toString('latin1');
      if (!bytes.includes('\r\n\r\n')) return;
      wire.push(bytes.slice(0, bytes.indexOf('\r\n\r\n')));
      socket.end('HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}');
    });
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => new Promise(resolvePromise => server.close(resolvePromise)));
  const target = `http://127.0.0.1:${server.address().port}/mcp`;
  const headers = { 'mCp-MeThOd': 'tools/call', 'McP-NaMe': '\t test_tool  ', 'Mcp-Param-X': 'eyJ4IjoxfQ==' };
  await rawRequest(target, headers);
  const { hooks } = await nodeHooks(t, target);
  await rawRequest(target, headers);
  hooks.close();
  const stripAuthorization = value => value.split('\r\n').filter(line => !/^authorization:/i.test(line)).join('\r\n');
  assert.equal(stripAuthorization(wire[1]), wire[0]);
  assert.match(wire[1], /mCp-MeThOd: tools\/call\r\nMcP-NaMe: \t test_tool  \r\n/);
});

test('raw Node routes, ports, Host, redirects and reflected/oversized responses fail closed', async t => {
  const owned = await receiver(t, (_request, response) => response.end('{}'));
  for (const [url, headers] of [
    [`${owned.target}/other`, {}],
    [owned.target.replace('127.0.0.1', 'localhost'), {}],
    [owned.target, { Host: 'unrelated.example' }],
    [owned.target.replace(/:\d+\//, ':1/'), {}]
  ]) {
    const { hooks } = await nodeHooks(t, owned.target);
    await assert.rejects(rawRequest(url, headers));
    hooks.close();
  }
  assert.equal(owned.requests.length, 0);
  for (const [handler, limits, reason] of [
    [(_request, response) => response.writeHead(302, { Location: '/other' }).end(), {}, 'redirect-denied'],
    [(_request, response) => response.end(token), {}, 'credential-reflection'],
    [(_request, response) => response.end('x'.repeat(1024)), { maxResponseBytes: 512 }, 'response-limit']
  ]) {
    const target = await receiver(t, handler);
    const { boundary, hooks } = await nodeHooks(t, target.target, 'credential', limits);
    await assert.rejects(rawRequest(target.target));
    assert.equal(boundary.violation, reason);
    hooks.close();
  }
});

test('pinned raw Node header scenarios execute unchanged against owned authenticated HTTP', async t => {
  const owned = await receiver(t, async (request, response) => {
    assert.equal(request.headers.authorization, `Bearer ${token}`);
    let text = '';
    for await (const chunk of request) text += chunk;
    const message = JSON.parse(text);
    response.setHeader('content-type', 'application/json');
    if (message.method === 'tools/list') {
      response.end(JSON.stringify({ jsonrpc: '2.0', id: message.id, result: { tools: [{
        name: 'owned_header_tool', description: 'Owned header fixture', inputSchema: { type: 'object', properties: {
          greeting: { type: 'string', 'x-mcp-header': 'Greeting' }
        }, required: ['greeting'] }
      }], resultType: 'complete', ttlMs: 0, cacheScope: 'private' } }));
    } else {
      response.writeHead(400).end(JSON.stringify({ jsonrpc: '2.0', id: message.id,
        error: { code: -32020, message: 'Owned header mismatch fixture' } }));
    }
  });
  for (const scenarioId of ['http-header-validation', 'http-custom-header-server-validation']) {
    const before = owned.requests.length;
    const result = await worker(owned, { scenarioId });
    assert.equal(result.blocked, undefined, JSON.stringify(result));
    const checks = JSON.parse(result.checksJson);
    assert.ok(checks.length > 0);
    assert.ok(checks.some(check => check.status === 'FAILURE'), 'Preserve failures from this deliberately incomplete fixture.');
    assert.ok(owned.requests.length > before + 1, 'Must exercise raw requests, not only SDK discovery.');
  }
});

test('cancelling a worker in a raw Node request closes its owned socket', async t => {
  let observed;
  const arrived = new Promise(resolvePromise => { observed = resolvePromise; });
  const owned = await receiver(t, async (request, response) => {
    if (!request.headers['user-agent']) {
      observed(request);
      return;
    }
    let text = '';
    for await (const chunk of request) text += chunk;
    const message = JSON.parse(text);
    response.setHeader('content-type', 'application/json');
    response.end(JSON.stringify({ jsonrpc: '2.0', id: message.id, result: { tools: [{
      name: 'owned_header_tool', description: 'Owned header fixture', inputSchema: { type: 'object', properties: {} }
    }], resultType: 'complete', ttlMs: 0, cacheScope: 'private' } }));
  });
  const controller = new AbortController();
  const pending = worker(owned, { scenarioId: 'http-header-validation', signal: controller.signal });
  const request = await arrived;
  const closed = once(request.socket, 'close');
  controller.abort();
  assert.equal((await pending).blocked, 'cancelled');
  await closed;
});

  async function ownedCertificate(t, address = '127.0.0.1') {
    const directory = await mkdtemp(join(process.cwd(), '.adapter-tls-fixture-'));
    t.after(() => rm(directory, { recursive: true, force: true }));
    const filePath = join(directory, 'ca.pem');
    const keyPath = join(directory, 'key.pem');
    await promisify(execFile)('openssl', [
      'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
      '-keyout', keyPath, '-out', filePath, '-subj', '/CN=owned-conformance-fixture',
      '-addext', 'basicConstraints=critical,CA:TRUE', '-addext', `subjectAltName=IP:${address}`
    ], { cwd: directory, env: { PATH: process.env.PATH }, timeout: 10000, maxBuffer: 65536 });
    return { filePath, keyPath, key: await readFile(keyPath), cert: await readFile(filePath) };
  }

  async function tlsReceiver(t, certificate, handler) {
    const requests = [];
    const server = https.createServer(certificate, async (request, response) => {
      requests.push({ method: request.method, headers: request.headers });
      if (handler) return handler(request, response);
      let body = '';
      for await (const chunk of request) body += chunk;
      if (!request.headers.authorization) {
        response.writeHead(request.headers.host === 'evil.example.com' ? 403 : 200).end('{}');
        return;
      }
      if (request.headers.authorization !== `Bearer ${token}`) { response.writeHead(401).end('{}'); return; }
      const message = body ? JSON.parse(body) : {};
      const result = message.method === 'initialize' ? {
        protocolVersion: message.params.protocolVersion, capabilities: { tools: {} },
        serverInfo: { name: 'owned-tls', version: '1' }
      } : message.method === 'tools/list' ? { resultType: 'complete', ttlMs: 0, cacheScope: 'private', tools: [{
        name: 'owned_header_tool', description: 'Owned header fixture', inputSchema: { type: 'object', properties: {
          greeting: { type: 'string', 'x-mcp-header': 'Greeting' }
        }, required: ['greeting'] }
      }, {
        name: 'owned_second_tool', description: 'Owned ordering fixture', inputSchema: { type: 'object', properties: {} }
      }] } : undefined;
      response.setHeader('content-type', 'application/json');
      response.writeHead(result ? 200 : 400).end(JSON.stringify({
        jsonrpc: '2.0', id: message.id ?? null,
        ...(result ? { result } : { error: { code: -32020, message: 'Owned TLS fixture mismatch' } })
      }));
    });
    server.listen(0, '127.0.0.1');
    await once(server, 'listening');
    t.after(async () => { server.closeAllConnections(); await new Promise(resolvePromise => server.close(resolvePromise)); });
    const target = `https://127.0.0.1:${server.address().port}/mcp`;
    return { target, requests, config: { ...config(target), caCertificate: { target, filePath: certificate.filePath } } };
  }

  test('HTTPS runs pinned modern tools, both raw header scenarios and credential-free DNS with scoped CA trust', async t => {
    const certificate = await ownedCertificate(t);
    const owned = await tlsReceiver(t, certificate);
    const pin = await loadConformancePin();
    const nativeRequest = http.request;
    for (const scenarioId of ['tools-list', 'http-header-validation', 'http-custom-header-server-validation', 'dns-rebinding-protection']) {
      const before = owned.requests.length;
      const dns = scenarioId === 'dns-rebinding-protection';
      const result = await worker(owned, {
        scenarioId, config: owned.config, intention: dns ? 'omit' : 'credential', token: dns ? undefined : token
      });
      assert.equal(result.blocked, undefined, JSON.stringify(result));
      const checks = JSON.parse(result.checksJson);
      assert.ok(checks.length > 0);
      if (scenarioId === 'tools-list') {
        assert.equal(checks.find(check => check.id === 'tools-list').status, 'SUCCESS');
        assert.equal(checks.find(check => check.id === 'tools-list-deterministic-order').status, 'SUCCESS');
        assert.equal(checks.find(check => check.id === 'wire-schema-valid').status, 'SUCCESS');
        assert.ok(owned.requests.slice(before).every(request =>
          request.headers['mcp-method'] === 'tools/list' &&
          request.headers['mcp-protocol-version'] === pin.requirementSet.revision));
      }
      assert.ok(owned.requests.length > before + 1, 'Must observe actual governed HTTPS requests.');
      if (scenarioId.startsWith('http-')) {
        assert.ok(owned.requests.slice(before).some(request => request.headers['user-agent'] === undefined),
          'Must observe the native HTTPS raw path, not only fetch discovery.');
      }
    }
    assert.equal(http.request, nativeRequest, 'Do not replace global HTTP functions.');
    assert.ok(owned.requests.some(request => request.headers.host === 'evil.example.com' && !request.headers.authorization));
  });

  test('HTTPS module adaptation is wire-identical to native HTTPS except added Authorization', async t => {
    const originalTrust = getCACertificates('default');
    const certificate = await ownedCertificate(t);
    const wire = [];
    const server = createTlsServer(certificate, socket => {
      let bytes = '';
      socket.on('data', chunk => {
        bytes += chunk.toString('latin1');
        if (!bytes.includes('\r\n\r\n')) return;
        wire.push(bytes.slice(0, bytes.indexOf('\r\n\r\n')));
        socket.end('HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}');
      });
    });
    server.listen(0, '127.0.0.1');
    await once(server, 'listening');
    t.after(() => new Promise(resolvePromise => server.close(resolvePromise)));
    const target = `https://127.0.0.1:${server.address().port}/mcp`;
    const headers = { 'Content-Length': 2, 'mCp-MeThOd': 'tools/call', 'McP-NaMe': '\t test_tls  ', 'Mcp-Param-X': 'eyJ4IjoxfQ==' };
    async function collect(request) {
      return new Promise((resolvePromise, rejectPromise) => {
        request.once('error', rejectPromise);
        request.once('response', response => { response.resume(); response.once('end', resolvePromise); });
        request.end('{}');
      });
    }
    await collect(https.request(target, { method: 'POST', headers, ca: certificate.cert }));
    const boundary = await createRequestBoundary({
      installationRoot, config: { ...config(target), caCertificate: { target, filePath: certificate.filePath } },
      intention: 'credential', token, guard: new CredentialGuard([token]), counters: counters()
    });
    const { manifest } = await loadAdapterDescriptor(await loadConformancePin());
    const hooks = installNodeHttpHooks(boundary, manifest);
    t.after(() => hooks.close());
    const adapted = createTargetHttpModule(boundary);
    const url = new URL(target);
    await collect(adapted.request({ hostname: url.hostname, port: url.port, path: url.pathname, method: 'POST', headers }));
    assert.equal(wire[1].split('\r\n').filter(line => !/^authorization:/i.test(line)).join('\r\n'), wire[0]);
    await new Promise((resolvePromise, rejectPromise) => {
      const request = adapted.get(target, response => { response.resume(); response.once('end', resolvePromise); });
      request.once('error', rejectPromise);
    });
    assert.match(wire[2], /^GET \/mcp HTTP\/1.1/);
    assert.deepEqual(getCACertificates('default'), originalTrust);
    assert.equal(http.request, (await import('node:http')).request);
    assert.throws(() => adapted.request(target.replace('/mcp', '/wrong')), /request-target-denied/);
    assert.throws(() => adapted.request(target, { rejectUnauthorized: false }), /unsupported-runner-http-options/);
  });

  test('TLS requires trusted issuer and physical target identity; CA references reject private keys and unsafe files', async t => {
    const good = await ownedCertificate(t);
    const wrongHost = await ownedCertificate(t, '127.0.0.2');
    const validServer = await tlsReceiver(t, good);
    let result = await worker(validServer, { config: config(validServer.target) });
    assert.equal(result.blocked, 'tls-validation-failed');
    assert.equal(validServer.requests.length, 0);
    const badServer = await tlsReceiver(t, wrongHost);
    result = await worker(badServer, { config: badServer.config });
    assert.equal(result.blocked, 'tls-validation-failed');
    assert.equal(badServer.requests.length, 0);
    const { manifest } = await loadAdapterDescriptor(await loadConformancePin());
    for (const [owned, settings] of [[validServer, config(validServer.target)], [badServer, badServer.config]]) {
      const boundary = await createRequestBoundary({
        installationRoot, config: settings, intention: 'credential', token,
        guard: new CredentialGuard([token]), counters: counters()
      });
      const hooks = installNodeHttpHooks(boundary, manifest);
      t.after(() => hooks.close());
      const adapted = createTargetHttpModule(boundary);
      await assert.rejects(new Promise((resolvePromise, rejectPromise) => {
        const request = adapted.get(owned.target, response => { response.resume(); resolvePromise(); });
        request.once('error', rejectPromise);
      }));
      assert.equal(boundary.violation, 'tls-validation-failed');
      assert.equal(owned.requests.length, 0);
      hooks.close();
    }
    await assert.rejects(loadCaCertificate({
      ...validServer.config, caCertificate: { target: validServer.target, filePath: good.keyPath }
    }), /invalid-ca-certificate/);
    await chmod(good.filePath, 0o666);
    await assert.rejects(loadCaCertificate(validServer.config), /ca-certificate-owner-denied/);
    await chmod(good.filePath, 0o600);
    await writeFile(good.filePath, 'x'.repeat(65537));
    await assert.rejects(loadCaCertificate(validServer.config), /ca-certificate-size-limit/);
  });

  test('positive credential denial is prerequisite debt with preserved checks, not deliberate negative-token evidence', async t => {
    for (const status of [401, 403]) {
      const owned = await receiver(t, (_request, response) => response.writeHead(status).end('{}'));
      const positive = await worker(owned);
      assert.equal(positive.blocked, undefined, JSON.stringify(positive));
      assert.equal(positive.prerequisiteDebt, 'positive-credential-denied');
      assert.ok(JSON.parse(positive.checksJson).some(check => check.status === 'FAILURE'));
      const omitted = await worker(owned, { intention: 'omit', token: undefined });
      assert.equal(omitted.prerequisiteDebt, undefined);
      const { boundary, hooks } = await nodeHooks(t, owned.target);
      assert.equal((await rawRequest(owned.target, { Authorization: 'Bearer intentionally-wrong-test-token' })).status, status);
      assert.equal(boundary.prerequisiteDebt, undefined);
      hooks.close();
    }
    const owned = await receiver(t, (_request, response) => response.writeHead(401).end('{}'));
    const pin = await loadConformancePin();
    const ids = [
      'tools-list',
      ...pin.requirementSet.requiredServerScenarios.filter(id => id !== 'tools-list'),
      ...pin.requirementSet.notScoredServerScenarios.map(item => item.scenarioId)
    ];
    const result = await runAdaptedConformance({
      installationRoot, pin, environment: { OWNED_TOKEN: token },
      config: { ...config(owned.target, { runTimeoutMs: 1200 }),
        credential: { target: owned.target, environmentVariable: 'OWNED_TOKEN' },
        scenarioAuth: ids.map(scenarioId => ({ scenarioId, intention: 'credential' })) }
    });
    assert.notEqual(result.state, 'completed');
    assert.ok(result.adapter.blockedScenarios.some(item => item.scenarioId === 'tools-list' &&
      item.reason === 'positive-credential-denied' && item.executionState === 'partial'));
    assert.ok(result.scenarios.some(item => item.scenarioId === 'tools-list'), 'Keep original safe observed checks alongside debt.');
    assert.ok(result.adapter.blockedScenarios.filter(item => item.executionState === 'notStarted')
      .every(item => !result.scenarios.some(scenario => scenario.scenarioId === item.scenarioId)));
  });
test('DNS Host probes require credential-free omit, with a successful non-auth positive control', async t => {
  const guarded = await receiver(t, (request, response) => {
    response.writeHead(request.headers.host === 'evil.example.com' ? 403 : 200,
      { 'content-type': 'application/json' }).end('{}');
  });
  let result = await worker(guarded, { scenarioId: 'dns-rebinding-protection', intention: 'omit', token: undefined });
  assert.equal(result.blocked, undefined, JSON.stringify(result));
  assert.ok(JSON.parse(result.checksJson).filter(check => check.id.startsWith('localhost-host-')).every(check => check.status === 'SUCCESS'));
  assert.ok(guarded.requests.every(request => request.headers.authorization === undefined));
  const before = guarded.requests.length;
  result = await worker(guarded, { scenarioId: 'dns-rebinding-protection', intention: 'omit' });
  assert.equal(result.blocked, 'dns-requires-credential-free-omit');
  assert.equal(guarded.requests.length, before);
  const authenticated = await receiver(t, (_request, response) => response.writeHead(401).end('{}'));
  result = await worker(authenticated, { scenarioId: 'dns-rebinding-protection', intention: 'omit', token: undefined });
  assert.equal(result.blocked, 'dns-authentication-required');
  assert.equal(result.checksJson, undefined);
  const indiscriminate = await receiver(t, (_request, response) => response.writeHead(403).end('{}'));
  result = await worker(indiscriminate, { scenarioId: 'dns-rebinding-protection', intention: 'omit', token: undefined });
  assert.equal(result.blocked, 'dns-positive-control-unavailable');
  const vulnerable = await receiver(t, (_request, response) => response.writeHead(200).end('{}'));
  result = await worker(vulnerable, { scenarioId: 'dns-rebinding-protection', intention: 'omit', token: undefined });
  assert.equal(result.blocked, undefined, JSON.stringify(result));
  assert.equal(JSON.parse(result.checksJson).find(check => check.id === 'localhost-host-rebinding-rejected').status, 'FAILURE');
});
