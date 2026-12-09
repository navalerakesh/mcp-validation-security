import assert from "node:assert/strict";
import { execFile, spawn } from "node:child_process";
import { once } from "node:events";
import { createHash, randomBytes } from "node:crypto";
import { createServer } from "node:http";
import { promisify } from "node:util";
import { access, chmod, copyFile, mkdtemp, mkdir, readdir, readFile, realpath, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, dirname, isAbsolute, join, parse, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { config } from "../src/config.js";
import { parse as parseYaml } from "yaml";

const packageRoot = dirname(fileURLToPath(new URL("../package.json", import.meta.url)));

function runtimeEnvironment(): Record<string, string> {
  const environment: Record<string, string> = {};
  for (const name of config.cliEnvironment.runtime) {
    const value = process.env[name];
    if (value !== undefined) environment[name] = value;
  }
  return environment;
}

function record(value: unknown): Record<string, unknown> {
  assert.ok(value !== null && typeof value === "object" && !Array.isArray(value));
  return value as Record<string, unknown>;
}

async function createPrivateAssessmentDirectory(path: string): Promise<void> {
  if (process.platform === "win32") {
    await promisify(execFile)("pwsh.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-File",
      resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/private-assessment-directory.ps1"),
      "-Operation", "CreateDirectory", "-Path", path], { timeout: 15_000 });
  } else await mkdir(path, { mode: 0o700 });
}

async function assertPrivateAssessmentJournal(path: string): Promise<void> {
  if (process.platform === "win32") {
    await promisify(execFile)("pwsh.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-File",
      resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/private-assessment-directory.ps1"),
      "-Operation", "AssertFile", "-Path", path], { timeout: 15_000 });
  } else assert.equal((await stat(path)).mode & 0o777, 0o600);
}

async function assertSafeMethodAudit(path: string): Promise<unknown[]> {
  const observed = (await readFile(path, "utf8")).trim().split("\n").map(line => record(JSON.parse(line)).method);
  assert.ok(observed.includes("initialize") && observed.includes("tools/list"));
  assert.ok(!observed.some(method => ["tools/call", "resources/read", "prompts/get"].includes(String(method))),
    "Safe-mode non-execution must be proven by the target-side method audit, not only reported booleans.");
  const allowedMethods = new Set(["initialize", "notifications/initialized", "notifications/cancelled", "ping",
    "tools/list", "resources/list", "resources/templates/list", "prompts/list"]);
  assert.ok(observed.every(method => allowedMethods.has(String(method))), "Safe fixture received an unexpected method or malformed probe.");
  return observed;
}

async function waitFor(check: () => Promise<boolean>, deadline: AbortSignal = AbortSignal.timeout(10_000)): Promise<void> {
  while (!(await check())) await delay(20, undefined, { signal: deadline });
}

function isAlive(pid: unknown): boolean {
  assert.ok(typeof pid === "number" && Number.isInteger(pid) && pid > 0 && pid !== process.pid);
  try { process.kill(pid, 0); return true; }
  catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ESRCH") return false;
    throw error;
  }
}

for (const protocol of ["2025-11-25", "2026-07-28"]) {
  test(`Actual CLI discovery retains safe tool contracts without invocation: ${protocol}`, { timeout: 30_000 }, async () => {
    const cli = process.env.MCPVAL_INTEGRATION_CLI;
    assert.ok(cli);
    const root = await mkdtemp(join(tmpdir(), "mcpval-discovery-contract-"));
    const credential = randomBytes(32).toString("hex");
    const methods: string[] = [];
    const inputSchema = { type: "object", properties: { id: { type: "integer" } }, required: ["id"] };
    const target = createServer(async (request, response) => {
      if (request.method !== "POST") { response.writeHead(405); response.end(); return; }
      let body = "";
      for await (const chunk of request) body += String(chunk);
      const message = record(JSON.parse(body));
      const method = String(message.method);
      methods.push(method);
      if (!("id" in message)) { response.writeHead(202); response.end(); return; }
      let result: Record<string, unknown>;
      switch (method) {
        case "initialize":
          result = { protocolVersion: protocol, capabilities: { tools: {} }, serverInfo: { name: "owned-discovery", version: "1" } };
          break;
        case "server/discover":
          result = { supportedVersions: [protocol], capabilities: { tools: {} } };
          break;
        case "tools/list":
          result = { tools: [
            { name: "safe-read", inputSchema, outputSchema: { type: "object", properties: { value: { type: "string" } } },
              annotations: { readOnlyHint: true, destructiveHint: false } },
            { name: "private-schema", inputSchema: { type: "object", properties: { value: { type: "string", enum: [credential] } } } },
          ] };
          break;
        default:
          response.writeHead(200, { "content-type": "application/json" });
          response.end(JSON.stringify({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "Not supported by owned fixture" } }));
          return;
      }
      if (protocol === "2026-07-28") Object.assign(result, { resultType: "complete", cacheScope: "private", ttlMs: 60000 });
      response.writeHead(200, { "content-type": "application/json" });
      response.end(JSON.stringify({ jsonrpc: "2.0", id: message.id, result }));
    });
    await new Promise<void>(resolveListen => target.listen(0, "127.0.0.1", resolveListen));
    try {
      const address = target.address();
      assert.ok(address && typeof address === "object");
      const configurationFile = join(root, "config.json");
      await writeFile(configurationFile, JSON.stringify({
        server: { endpoint: `http://127.0.0.1:${address.port}/mcp`, transport: "http", protocolVersion: protocol, authentication: {
          type: "bearer", tokenRef: { provider: "environment", name: "MCPVAL_DISCOVERY_TEST_TOKEN" },
        } },
        execution: { mode: "safe", allowPrivateAddresses: true, maxRequests: 20 },
      }), { mode: 0o600 });
      const { stdout, stderr } = await promisify(execFile)(cli, ["discover", "--config", configurationFile,
        "--protocol-era", protocol === "2026-07-28" ? "modern" : "legacy",
        "--format", "json", "--output-format", "json"], {
        cwd: root, timeout: 20_000, maxBuffer: 1024 * 1024,
        env: { ...process.env, MCPVAL_DISCOVERY_TEST_TOKEN: credential, MCPVAL_BEARER_TOKEN: "" },
      });
      assert.ok(!stdout.includes(credential) && !stderr.includes(credential));
      const tools = record(record(JSON.parse(stdout)).result).supportedTools;
      assert.ok(Array.isArray(tools));
      const safe = tools.map(record).find(tool => tool.name === "safe-read");
      const withheld = tools.map(record).find(tool => tool.name === "private-schema");
      assert.ok(safe && withheld);
      assert.deepEqual(safe.inputSchema, inputSchema);
      assert.equal(record(record(record(safe.outputSchema).properties).value).type, "string");
      assert.equal(record(safe.annotations).readOnlyHint, true);
      assert.deepEqual(safe.metadataAvailability, { inputSchema: "observed", outputSchema: "observed", annotations: "observed" });
      assert.equal(withheld.inputSchema, null);
      assert.equal(record(withheld.metadataAvailability).inputSchema, "withheld");
      assert.ok(methods.includes("tools/list"));
      assert.ok(methods.every(method => ["initialize", "notifications/initialized", "server/discover", "tools/list",
        "resources/list", "resources/templates/list", "prompts/list", "ping"].includes(method)),
      "Discovery must not invoke tools or issue active probes.");
    } finally {
      await new Promise<void>((resolveClose, reject) => target.close(error => error ? reject(error) : resolveClose()));
      await rm(root, { recursive: true, force: true });
    }
  });
}

test("Actual active CLI run preserves the STDIO session after notification observation", { timeout: 60_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli, "A freshly built CLI is required.");
  const root = await mkdtemp(join(tmpdir(), "mcpval-active-"));
  try {
    for (const file of ["mcp-fixture-compliant.cjs", "mcp-fixture-runtime.cjs"])
      await copyFile(resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers", file), join(root, file));
    const audit = join(root, "methods.jsonl");
    const server = `${JSON.stringify(process.execPath)} mcp-fixture-compliant.cjs --audit-methods ${JSON.stringify(audit)}`;
    const memoryConfiguration = join(root, "unsupported-memory.json");
    await writeFile(memoryConfiguration, JSON.stringify({
      validation: { categories: { performance: { testMemoryUsage: true } } },
    }));
    await assert.rejects(promisify(execFile)(cli,
      ["validate", "--server", server, "--assurance", "native", "--mode", "standard", "--config", memoryConfiguration],
      { cwd: root, timeout: 10_000, maxBuffer: 128 * 1024 }),
    error => record(error).code === 64 &&
      /TestMemoryUsage/.test(`${record(error).stdout ?? ""}${record(error).stderr ?? ""}`));
    await assert.rejects(access(audit), { code: "ENOENT" });
    await assert.rejects(promisify(execFile)(cli,
      ["validate", "--server", server, "--assurance", "comprehensive", "--mode", "standard"],
      { cwd: root, timeout: 10_000, maxBuffer: 128 * 1024 }),
    error => record(error).code === 64);
    await assert.rejects(access(audit), { code: "ENOENT" });
    try {
      await promisify(execFile)(cli, ["validate", "--server", server, "--assurance", "ci", "--mode", "standard",
        "--access", "public", "--protocol-era", "legacy", "--mcpspec", "2025-11-25",
        "--max-requests", "200", "--max-concurrency", "2", "--timeout", "10", "--output", join(root, "reports")],
      { cwd: root, timeout: 45_000, maxBuffer: 1024 * 1024 });
    } catch (error) {
      if (record(error).code !== 2) throw error;
    }
    const bundles = (await readdir(join(root, "reports"), { withFileTypes: true })).filter(entry => entry.isDirectory());
    assert.equal(bundles.length, 1);
    const bundle = join(root, "reports", bundles[0].name);
    const resultFile = (await readdir(bundle)).find(name => name.endsWith("-result.json"));
    assert.ok(resultFile);
    const result = record(JSON.parse(await readFile(join(bundle, resultFile), "utf8")));
    const measurements = record(result.measurements);
    assert.equal(record(measurements.protocolCompliance).status, "passed");
    const tools = record(measurements.toolValidation);
    assert.equal(tools.toolsDiscovered, 2);
    assert.equal(record(tools.catalogEnumeration).isComplete, true);
    assert.ok(Array.isArray(tools.toolResults) && tools.toolResults.length === 2);
    assert.ok(tools.toolResults.every(tool => record(tool).executionSuccessful === true));
    for (const [category, collection, success] of [
      ["resourceTesting", "resourceResults", "accessSuccessful"],
      ["promptTesting", "promptResults", "executionSuccessful"],
    ]) {
      const items = record(measurements[category])[collection];
      assert.ok(Array.isArray(items) && items.length > 0 && items.every(item => record(item)[success] === true));
    }
    const methods = (await readFile(audit, "utf8")).trim().split("\n").map(line => record(JSON.parse(line)).method);
    for (const method of ["notifications/initialized", "tools/call", "resources/read", "prompts/get"])
      assert.ok(methods.includes(method), `The owned target did not observe ${method}`);
    assert.equal(record(result.run).terminationOutcome, "succeeded");
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test("Actual CLI assesses explicit pattern-bearing wrapper tools without removing constraints", { timeout: 60_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli);
  const root = await mkdtemp(join(tmpdir(), "mcpval-wrapper-patterns-"));
  try {
    const fixture = [process.execPath, resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-compliant.cjs")]
      .map(value => JSON.stringify(value)).join(" ");
    const wrapperEntry = process.env.MCPVAL_INTEGRATION_SERVER ?? resolve(packageRoot, "dist/index.js");
    await access(wrapperEntry);
    const wrapper = [process.execPath, wrapperEntry]
      .map(value => JSON.stringify(value)).join(" ");
    const nestedRuntime = Object.fromEntries(Object.entries(runtimeEnvironment())
      .filter(([name]) => name === "HOME" || name === "USERPROFILE" || name.startsWith("DOTNET_")));
    const base = ownedAssertionConfiguration(1);
    const configuration = {
      ...base,
      server: { environment: { ...nestedRuntime, MCPVAL_CLI_PATH: cli, MCPVAL_ENABLE_LOCAL_EXECUTION: "true" } },
      execution: { ...base.execution, mode: "elevated", confirmElevatedRisk: true, timeoutSeconds: 30 },
      validation: { categories: { ...base.validation.categories,
        tools: { testParameterValidation: false, customScenarios: [
          { toolName: "health_check", parameters: { server: fixture, protocolEra: "legacy" },
            resultAssertion: { pointer: "/structuredContent/result/isHealthy", expected: true } },
          { toolName: "validate", parameters: { server: fixture, protocolEra: "legacy", assurance: "inventory" } },
        ] },
      } },
    };
    const path = join(root, "config.json");
    await writeFile(path, JSON.stringify(configuration), { mode: 0o600 });
    const { stdout, stderr } = await promisify(execFile)(cli, ["validate", "--server", wrapper, "--config", path,
      "--protocol-era", "legacy", "--mcpspec", "2025-11-25", "--output", join(root, "reports"), "--output-format", "json"],
    { cwd: root, timeout: 45_000, maxBuffer: 8 * 1024 * 1024,
      env: { ...process.env, GITHUB_ACTIONS: "true", MCPVAL_GITHUB_ANNOTATIONS: "true", MCPVAL_GITHUB_SUMMARY: "false" } });
    assert.match(stderr, /^::(?:notice|warning|error) /m, "Annotations must remain available on the diagnostic stream.");
    const result = record(record(JSON.parse(stdout)).result);
    const tools = record(record(result.measurements).toolValidation).toolResults;
    assert.ok(Array.isArray(tools));
    for (const name of ["health_check", "validate"]) {
      const tool = tools.map(record).find(item => item.toolName === name);
      assert.ok(tool);
      assert.equal(tool.executionSuccessful, true, JSON.stringify(tool.issues));
    }
    assert.equal(record(result.policyDecision).passed, true);
  } finally { await rm(root, { recursive: true, force: true }); }
});

test("Actual HTTP workload admits policy-capped target overlap, not only concurrent workers", { timeout: 30_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli);
  const root = await mkdtemp(join(tmpdir(), "mcpval-workload-overlap-"));
  let active = 0, peak = 0, calls = 0, coordinationExpired = false;
  let releaseMeasurements!: () => void;
  const measurementGate = new Promise<void>(resolveGate => { releaseMeasurements = resolveGate; });
  let deadline: ReturnType<typeof setTimeout> | undefined;
  const target = createServer(async (request, response) => {
    if (request.method !== "POST") { response.writeHead(405); response.end(); return; }
    let raw = "";
    for await (const chunk of request) raw += String(chunk);
    const message = record(JSON.parse(raw));
    let result: Record<string, unknown>;
    if (message.method === "server/discover") result = { supportedVersions: ["2026-07-28"], capabilities: { tools: {} } };
    else if (message.method === "tools/list") result = { tools: [{
      name: "get_counter", inputSchema: { type: "object", properties: {}, additionalProperties: false },
      annotations: { readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false },
    }] };
    else if (message.method === "tools/call") {
      active++; calls++; peak = Math.max(peak, active);
      if (calls > 2 && !deadline)
        deadline = setTimeout(() => { coordinationExpired = true; releaseMeasurements(); }, 5000);
      if (active === 3) {
        if (deadline) clearTimeout(deadline);
        releaseMeasurements();
      }
      if (calls > 2) await measurementGate;
      active--;
      result = { content: [{ type: "text", text: "42" }], structuredContent: { value: 42 } };
    } else {
      response.writeHead(200, { "content-type": "application/json" });
      response.end(JSON.stringify({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: "Owned unsupported method" } }));
      return;
    }
    response.writeHead(200, { "content-type": "application/json" });
    response.end(JSON.stringify({ jsonrpc: "2.0", id: message.id,
      result: { ...result, resultType: "complete", cacheScope: "public", ttlMs: 60000 } }));
  });
  await new Promise<void>(resolveListen => target.listen(0, "127.0.0.1", resolveListen));
  try {
    const address = target.address();
    assert.ok(address && typeof address === "object");
    const base = ownedAssertionConfiguration(42);
    const configuration = { ...base,
      execution: { ...base.execution, allowPrivateAddresses: true, maxConcurrency: 3, maxRequests: 40, timeoutSeconds: 15 },
      validation: { categories: { ...base.validation.categories,
        protocol: { testJsonRpcCompliance: false, testMessageFormat: false, testNotifications: false },
        performance: { testConcurrentRequests: false, testResponseTimes: false, testThroughput: false,
          responseTimeThresholdMs: 10000, loadTestDurationSeconds: 10,
          customScenarios: [{ name: "owned-overlap", target: "get_counter", requestCount: 6, warmupRequests: 1, concurrentUsers: 4 }] },
      } },
    };
    const path = join(root, "config.json");
    await writeFile(path, JSON.stringify(configuration), { mode: 0o600 });
    const { stdout, stderr } = await promisify(execFile)(cli, ["validate", "--server", `http://127.0.0.1:${address.port}/mcp`,
      "--config", path, "--access", "public", "--protocol-era", "modern", "--mcpspec", "2026-07-28",
      "--output-format", "json", "--output", join(root, "reports")],
    { timeout: 20_000, maxBuffer: 4 * 1024 * 1024,
      env: { ...process.env, GITHUB_ACTIONS: "true", MCPVAL_GITHUB_ANNOTATIONS: "true", MCPVAL_GITHUB_SUMMARY: "false" } });
    assert.match(stderr, /^::(?:notice|warning|error) /m, "CI diagnostics must not precede the JSON result on stdout.");
    const performance = record(record(record(record(JSON.parse(stdout)).result).measurements).performanceTesting);
    assert.equal(coordinationExpired, false, "Target requests must overlap before the fixture deadline releases them.");
    assert.equal(calls, 8, "One functional read, one warm-up and six measured reads.");
    assert.equal(peak, 3, "The target observes overlap at the execution cap, not the four requested workers.");
    assert.equal(record(performance.readWorkload).concurrency, 4);
    assert.equal(record(performance.readWorkload).effectiveTransportConcurrency, 3);
    assert.equal(record(performance.loadTesting).successfulRequests, 6);
  } finally {
    if (deadline) clearTimeout(deadline);
    releaseMeasurements();
    await new Promise<void>((resolveClose, reject) => target.close(error => error ? reject(error) : resolveClose()));
    await rm(root, { recursive: true, force: true });
  }
});

for (const variant of ["performance-pass", "performance-threshold", "performance-rpc-error"] as const) {
  test(`Actual CLI catalog performance evidence: ${variant}`, { timeout: 60_000 }, async () => {
    const cli = process.env.MCPVAL_INTEGRATION_CLI;
    assert.ok(cli, "A freshly built CLI is required.");
    const root = await mkdtemp(join(tmpdir(), "mcpval-performance-"));
    try {
      for (const file of ["mcp-fixture-compliant.cjs", "mcp-fixture-runtime.cjs"])
        await copyFile(resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers", file), join(root, file));
      const server = `${JSON.stringify(process.execPath)} mcp-fixture-compliant.cjs --catalog-delay-ms 30${variant === "performance-rpc-error" ? " --catalog-rpc-error" : ""}`;
      const configuration = join(root, "configuration.json");
      await writeFile(configuration, JSON.stringify({
        validation: { categories: { performance: {
          testConcurrentRequests: false, responseTimeThresholdMs: variant === "performance-threshold" ? 1 : 10000,
        } } },
      }));
      let exit = 0;
      try {
        await promisify(execFile)(cli, ["validate", "--server", server, "--config", configuration,
          "--assurance", "native", "--mode", "standard", "--protocol-era", "legacy", "--mcpspec", "2025-11-25",
          "--max-requests", "1000", "--timeout", "10", "--output", join(root, "reports")],
        { cwd: root, timeout: 45_000, maxBuffer: 1024 * 1024 });
      } catch (error) {
        assert.equal(typeof record(error).code, "number");
        exit = Number(record(error).code);
      }
      assert.equal(exit, variant === "performance-pass" ? 0 : 1);
      const bundle = join(root, "reports", (await readdir(join(root, "reports")))[0]);
      const files = await readdir(bundle);
      const jsonName = files.find(name => name.endsWith("-result.json"));
      const htmlName = files.find(name => name.endsWith("-report.html"));
      assert.ok(jsonName && htmlName);
      const result = record(JSON.parse(await readFile(join(bundle, jsonName), "utf8")));
      const performance = record(record(result.measurements).performanceTesting);
      const load = record(performance.loadTesting);
      assert.equal(performance.status, variant === "performance-pass" ? "passed" : "failed");
      assert.equal(record(performance.throughput).meetsPerformanceTargets, variant === "performance-pass");
      const html = await readFile(join(bundle, htmlName), "utf8");
      assert.ok(Array.isArray(performance.findings));
      if (variant !== "performance-pass") {
        const rule = variant === "performance-threshold"
          ? "MCP.POLICY.PERFORMANCE.RESPONSE_TIME_THRESHOLD" : "MCP.POLICY.PERFORMANCE.CATALOG_OPERATION_FAILED";
        const finding = performance.findings.map(record).find(item => item.ruleId === rule);
        assert.ok(finding);
        assert.equal(finding.observedOutcome, "failed");
        assert.equal(finding.source, "guideline");
        assert.ok(html.includes(String(finding.summary)), "The human report must retain the recorded policy/operation finding.");
        if (variant === "performance-rpc-error") {
          assert.equal(load.successfulRequests, 0);
          assert.equal(load.failedRequests, load.totalRequests);
        }
      } else {
        assert.ok(Number(load.successfulRequests) > 0);
        assert.equal(load.failedRequests, 0);
      }
    } finally { await rm(root, { recursive: true, force: true }); }
  });
}

function ownedAssertionConfiguration(expected: string | number) {
  return {
    assurance: { profile: "inventory" },
    execution: { mode: "standard", maxRequests: 500, maxConcurrency: 1, timeoutSeconds: 10 },
    validation: { categories: {
      protocol: { testMessageFormat: false, testNotifications: false },
      tools: { testParameterValidation: false, customScenarios: [{
        toolName: "get_counter", parameters: {},
        resultAssertion: { pointer: "/structuredContent/value", expected },
      }] },
      security: { testInputValidation: false, testMalformedMessages: false, testInjectionAttacks: false, testAuthenticationBypass: false },
      performance: { testConcurrentRequests: false, testResponseTimes: false, testThroughput: false },
      errorHandling: { testInvalidMethods: false, testMalformedJson: false, testConnectionInterruption: false,
        testTimeoutHandling: false, testGracefulDegradation: false },
    } },
  };
}

for (const variant of ["pass", "threshold", "fault", "wrong-result", "deadline", "deadline-before-measurement", "not-read-only"] as const) {
  test(`Actual CLI read-operation workload: ${variant}`, { timeout: 60_000 }, async () => {
    const cli = process.env.MCPVAL_INTEGRATION_CLI;
    assert.ok(cli, "A freshly built CLI is required.");
    const deadlineCase = variant === "deadline" || variant === "deadline-before-measurement";
    const evidence = process.env.MCPVAL_READ_WORKLOAD_EVIDENCE_DIRECTORY;
    if (evidence) await mkdir(evidence, { recursive: true });
    const root = await mkdtemp(join(evidence ?? tmpdir(), `mcpval-read-${variant}-`));
    try {
      for (const file of ["mcp-fixture-assertion.cjs", "mcp-fixture-runtime.cjs"])
        await copyFile(resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers", file), join(root, file));
      const audit = join(root, "methods.jsonl"), state = join(root, "state.json");
      await writeFile(state, JSON.stringify({ mode: "complete", value: 42,
        delayMs: variant === "deadline-before-measurement" ? 1000 : 30,
        readOnly: variant !== "not-read-only",
        ...(variant === "fault" ? { failAfter: 2 } : {}),
        ...(variant === "wrong-result" ? { wrongAfter: 2 } : {}),
        ...(deadlineCase ? { holdAfter: 2 } : {}),
      }));
      const base = ownedAssertionConfiguration(42);
      const configuration = { ...base, validation: { categories: { ...base.validation.categories,
        protocol: { testJsonRpcCompliance: false, testMessageFormat: false, testNotifications: false },
        performance: { ...base.validation.categories.performance,
          loadTestDurationSeconds: deadlineCase ? 1 : 10,
          responseTimeThresholdMs: variant === "threshold" ? 1 : 10000,
          customScenarios: [{ name: "owned-counter-read", target: "get_counter", requestCount: 3, warmupRequests: 1, concurrentUsers: 1 }],
        },
      } } };
      const configurationFile = join(root, "configuration.json");
      await writeFile(configurationFile, JSON.stringify(configuration));
      const server = `${JSON.stringify(process.execPath)} ${JSON.stringify(join(root, "mcp-fixture-assertion.cjs"))} --state-file ${JSON.stringify(state)} --audit-methods ${JSON.stringify(audit)}`;
      let exit = 0, consoleOutput = "";
      try {
        const completed = await promisify(execFile)(cli, ["validate", "--server", server, "--config", configurationFile,
          "--protocol-era", "modern", "--mcpspec", "2026-07-28", "--report-detail", "full", "--output", join(root, "reports")],
        { cwd: root, timeout: 30_000, maxBuffer: 1024 * 1024 });
        consoleOutput = completed.stdout;
      } catch (error) {
        assert.equal(typeof record(error).code, "number");
        exit = Number(record(error).code);
        consoleOutput = `${record(error).stdout ?? ""}\n${record(error).stderr ?? ""}`;
      }
      const expectedExit = variant === "pass" ? 0 : 1;
      assert.equal(exit, expectedExit, consoleOutput);
      const bundle = join(root, "reports", (await readdir(join(root, "reports")))[0]);
      const files = await readdir(bundle);
      const resultName = files.find(name => name.endsWith("-result.json"));
      const htmlName = files.find(name => name.endsWith("-report.html"));
      const markdownName = files.find(name => name.endsWith("-report.md"));
      assert.ok(resultName && htmlName && markdownName);
      const resultPath = join(bundle, resultName);
      const result = record(JSON.parse(await readFile(resultPath, "utf8")));
      const performance = record(record(result.measurements).performanceTesting);
      const workload = record(performance.readWorkload), load = record(performance.loadTesting);
      assert.equal(workload.model, "closed-loop");
      assert.equal(workload.toolName, "get_counter");
      const warmup = record(workload.warmup);
      let measuredRequests = variant === "not-read-only" ? 0 : 3;
      let startedWarmups = variant === "not-read-only" ? 0 : 1;
      let completedWarmups = startedWarmups;
      if (deadlineCase) {
        assert.equal(performance.status, "inconclusive");
        assert.equal(performance.measurementDisposition, "timedOut");
        assert.equal(workload.deadlineSeconds, 1);
        assert.ok(load.totalRequests === 0 || load.totalRequests === 1,
          "The first measured call is held; expiry may prevent it from starting but must prevent subsequent calls.");
        assert.ok(warmup.totalRequests === 0 || warmup.totalRequests === 1);
        assert.ok(warmup.successfulRequests === 0 || warmup.successfulRequests === 1);
        measuredRequests = load.totalRequests;
        if (variant === "deadline-before-measurement") assert.equal(measuredRequests, 0);
        startedWarmups = warmup.totalRequests;
        completedWarmups = warmup.successfulRequests;
        assert.ok(completedWarmups <= startedWarmups);
        assert.equal(warmup.failedRequests, 0);
        if (measuredRequests > 0) assert.equal(completedWarmups, 1);
      } else {
        assert.equal(warmup.successfulRequests, completedWarmups);
      }
      assert.equal(load.totalRequests, measuredRequests);
      assert.equal(load.successfulRequests, deadlineCase || ["fault", "wrong-result", "not-read-only"].includes(variant) ? 0 : 3);
      assert.equal(load.failedRequests, variant === "fault" || variant === "wrong-result" ? 3 : 0);
      assert.equal(workload.assertionFailures, variant === "wrong-result" ? 3 : 0);
      assert.equal(workload.unconfirmedMeasurements, deadlineCase ? measuredRequests : 0);
      assert.equal(workload.unstartedMeasurements, 3 - measuredRequests);
      const claims = record(result.assurance).claims;
      assert.ok(Array.isArray(claims));
      const workloadClaim = claims.map(record).find(claim =>
        record(claim.metadata).layerId === "performance-read-workload");
      assert.ok(workloadClaim);
      assert.equal(workloadClaim.outcome, variant === "pass" ? "satisfied" :
        deadlineCase || variant === "not-read-only" ? "incomplete" : "violated");
      assert.equal(record(result.policyDecision).passed, variant === "pass");
      for (const suffix of ["results.junit.xml", "results.sarif.json"]) {
        const name = files.find(file => file.endsWith(suffix));
        assert.ok(name);
        if (variant !== "pass" || suffix === "results.junit.xml")
          assert.ok((await readFile(join(bundle, name), "utf8")).includes(String(workloadClaim.claimId)),
            `${suffix} must retain the workload claim identity within its diagnostic role.`);
      }
      const observed = (await readFile(audit, "utf8")).trim().split("\n").map(line => record(JSON.parse(line)).method);
      const observedCalls = observed.filter(method => method === "tools/call").length;
      if (deadlineCase) {
        assert.ok(observedCalls >= 1 + completedWarmups &&
          observedCalls <= 1 + startedWarmups + measuredRequests,
          "Target-side calls must agree with completed warm-up and bounded attempted work; no extra calls after expiry.");
      } else {
        assert.equal(observedCalls, variant === "not-read-only" ? 0 : 5,
          "The target must observe exactly the functional call, warm-up, and bounded measurements, with no replay.");
      }
      for (const name of [htmlName, markdownName]) {
        const text = await readFile(join(bundle, name), "utf8");
        assert.match(text, /Read-operation workload/);
        assert.match(text, /Warm-up:/);
        assert.match(text, /not arrival-rate capacity/);
        assert.ok(!text.includes("/structuredContent/value"), "Private assertions must remain private.");
        assert.ok(!text.includes("owned-wrong-value"), "Wrong private results must not be persisted.");
      }
      const html = await readFile(join(bundle, htmlName), "utf8");
      if (variant === "threshold")
        assert.match(html, /class="decision-reason">Read-operation workload average latency/,
          "The opening decision must explain the actual workload breach, not a generic aggregate coverage failure.");
      await writeFile(join(root, "read-workload-receipt.json"), JSON.stringify({ variant, exit, resultPath,
        htmlPath: join(bundle, htmlName), calls: observed.filter(method => method === "tools/call").length }, null, 2));
    } finally { if (!evidence) await rm(root, { recursive: true, force: true }); }
  });
}

function savedAssessmentConfiguration(journal: string) {
  const binding = { caseId: "create", pointer: "/url", type: "integer",
    urlPathInteger: { expectedOrigin: "https://example.test", pathPrefix: "/approved-owner/approved-repository/issues/" } };
  const authority = { owner: "approved-owner", repo: "approved-repository" };
  const selected = (id: string, operation: string, method: string, extra: Record<string, unknown> = {}) => ({
    id, operation, toolName: operation === "Read" || operation === "VerifyCleanup" ? "issue_read" : "issue_write",
    arguments: { method, ...authority }, dependsOn: ["create"], ownedBy: "create", bindings: { issue_number: binding },
    identityArgument: "issue_number",
    resultSource: "text-content-json", ...extra,
  });
  const base = ownedAssertionConfiguration(1);
  return {
    ...base, execution: { ...base.execution, mode: "elevated", confirmElevatedRisk: true, timeoutSeconds: 30 },
    validation: { categories: { ...base.validation.categories,
      protocol: { testJsonRpcCompliance: false, testMessageFormat: false, testNotifications: false },
      prompts: { testPromptExecution: false },
      resources: { testResourceReading: false, testSubscriptions: false },
      tools: { testParameterValidation: false, assessmentPlan: {
        revision: "1.0.0", recoveryJournalPath: journal, cases: [
          { id: "create", operation: "Create", toolName: "issue_write", arguments: { method: "create", ...authority, value: "owned-private-argument-canary" },
            runOwnerArgument: "title", resultSource: "text-content-json",
            ownedIdentity: { output: binding, scopeArguments: ["owner", "repo"] } },
          selected("verify-created", "Read", "get", { verifyRunOwnerPointer: "/title",
            assertion: { pointer: "/value", expected: "owned-private-argument-canary" } }),
          selected("update", "Update", "update", { dependsOn: ["create", "verify-created"], arguments: { method: "update", ...authority, value: "owned-private-updated-canary" } }),
          selected("verify-updated", "Read", "get", { dependsOn: ["create", "update"], assertion: { pointer: "/value", expected: "owned-private-updated-canary" } }),
          selected("cleanup", "Cleanup", "cleanup"),
          selected("verify-cleanup", "VerifyCleanup", "get", { dependsOn: ["create", "cleanup"], assertion: { pointer: "/state", expected: "closed" } }),
        ],
      } },
    } },
  };
}

test("Actual CLI rejects private endpoint components before contact or journal creation", { timeout: 30_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli);
  const parent = resolve(packageRoot, "../.artifacts/assessment-integration");
  await mkdir(parent, { recursive: true, mode: 0o700 });
  const root = await mkdtemp(join(parent, "endpoint-"));
  let contacts = 0;
  const target = createServer((_request, response) => { contacts++; response.writeHead(503); response.end(); });
  await new Promise<void>(resolveListen => target.listen(0, "127.0.0.1", resolveListen));
  try {
    const address = target.address();
    assert.ok(address && typeof address === "object");
    const credential = randomBytes(32).toString("hex");
    const privateDirectory = join(root, "private");
    await createPrivateAssessmentDirectory(privateDirectory);
    const journal = join(privateDirectory, "run.jsonl"), output = join(root, "reports");
    const configuration = savedAssessmentConfiguration(journal);
    Object.assign(configuration.execution, { allowPrivateAddresses: true, timeoutSeconds: 1 });
    Object.assign(configuration, {
      server: { transport: "http", endpoint: `http://127.0.0.1:${address.port}/mcp?api_key=${credential}`, authentication: null },
      testExecution: { retryAttempts: 0 },
    });
    const configFile = join(privateDirectory, "config.json");
    await writeFile(configFile, JSON.stringify(configuration), { mode: 0o600 });
    let code = 0, consoleOutput = "";
    try {
      const response = await promisify(execFile)(cli, ["validate", "--config", configFile,
        "--protocol-era", "modern", "--mcpspec", "2026-07-28", "--output", output],
      { cwd: root, timeout: 15_000, maxBuffer: 1024 * 1024 });
      consoleOutput = response.stdout + response.stderr;
    } catch (error) {
      code = Number(record(error).code);
      consoleOutput = String(record(error).stdout ?? "") + String(record(error).stderr ?? "");
    }
    assert.equal(code, 64);
    assert.match(consoleOutput, /Saved assessment.*endpoint/);
    assert.equal(contacts, 0, "Private endpoint data must be rejected before any bootstrap or target call.");
    assert.ok(!consoleOutput.includes(credential));
    await assert.rejects(access(journal), { code: "ENOENT" });
    await assert.rejects(access(output), { code: "ENOENT" });
  } finally {
    await new Promise<void>((resolveClose, reject) => target.close(error => error ? reject(error) : resolveClose()));
    await rm(root, { recursive: true, force: true });
  }
});

test("Actual CLI rejects unsafe private journal storage before contact", { timeout: 60_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli);
  const parent = resolve(packageRoot, "../.artifacts/assessment-integration");
  await mkdir(parent, { recursive: true, mode: 0o700 });
  const root = await mkdtemp(join(parent, "storage-"));
  try {
    const privateDirectory = join(root, "private"), unsafeDirectory = join(root, "unsafe");
    await createPrivateAssessmentDirectory(privateDirectory);
    await mkdir(unsafeDirectory);
    if (process.platform !== "win32") await chmod(unsafeDirectory, 0o755);
    const existing = join(privateDirectory, "existing.jsonl");
    await writeFile(existing, "original recovery material");
    const fixture = resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assessment.cjs");
    const audit = join(root, "audit.jsonl"), state = join(root, "state.json");
    const server = [process.execPath, fixture, state, audit, "complete"].map(value => JSON.stringify(value)).join(" ");
    for (const [journal, output] of [
      [join(root, "missing", "run.jsonl"), join(root, "reports")],
      [join(unsafeDirectory, "run.jsonl"), join(root, "reports")],
      [join(privateDirectory, "public.jsonl"), privateDirectory],
      [existing, join(root, "reports")],
    ]) {
      const configurationFile = join(privateDirectory, "config.json");
      await writeFile(configurationFile, JSON.stringify(savedAssessmentConfiguration(journal)));
      await assert.rejects(promisify(execFile)(cli, ["validate", "--server", server, "--config", configurationFile,
        "--protocol-era", "modern", "--mcpspec", "2026-07-28", "--output", output],
      { cwd: root, timeout: 15_000, maxBuffer: 1024 * 1024 }), error => record(error).code === 64);
      await assert.rejects(access(audit), { code: "ENOENT" });
      await assert.rejects(access(state), { code: "ENOENT" });
      if (journal !== existing) await assert.rejects(access(journal), { code: "ENOENT" });
      assert.equal(await readFile(existing, "utf8"), "original recovery material");
    }
  } finally { await rm(root, { recursive: true, force: true }); }
});

for (const { variant, ignoreInheritedCtrlC } of (["complete", "delayed-complete", "failed-verification", "wrong-run-owner", "identity-switch", "invalid-binding", "catalog-with-binding-failure", "url-wrong-origin", "url-wrong-prefix", "url-encoded", "url-overflow", "secret-unrelated", "secret-binding", "malformed-text", "application-error", "rpc-error", "update-rpc-error", "budget", "timeout", "before-dispatch", "in-flight", "uncertain", "before-cleanup"] as const)
  .flatMap(variant => (process.platform === "win32" && variant === "before-dispatch" ? [false, true] : [false])
    .map(ignoreInheritedCtrlC => ({ variant, ignoreInheritedCtrlC })))) {
  test(`Actual CLI saved assessment durable boundary: ${variant}${ignoreInheritedCtrlC ? " (inherited Ctrl+C ignored)" : ""}`, { timeout: 60_000 }, async t => {
    const cli = process.env.MCPVAL_INTEGRATION_CLI;
    assert.ok(cli, "A freshly built actual CLI is required.");
    const parent = resolve(packageRoot, "../.artifacts/assessment-integration");
    await mkdir(parent, { recursive: true, mode: 0o700 });
    const root = await mkdtemp(join(parent, "owned-"));
    let closeOwnedProcess: (() => Promise<void>) | undefined;
    t.after(async () => {
      await closeOwnedProcess?.();
      await rm(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
    });
    {
      const privateDirectory = join(root, "private");
      await createPrivateAssessmentDirectory(privateDirectory);
      const journal = join(privateDirectory, "recovery.jsonl");
      const audit = join(root, "audit.jsonl"), state = join(root, "state.json"), output = join(root, "reports");
      const configurationFile = join(privateDirectory, "configuration.json");
      const configuration = savedAssessmentConfiguration(journal);
      const credential = variant.startsWith("secret-") ? randomBytes(32).toString("hex") : null;
      const credentialFile = join(privateDirectory, "fixture-credential-input");
      const childEnvironment = { ...process.env };
      if (credential) {
        childEnvironment.MCPVAL_ASSESSMENT_TEST_TOKEN = credential;
        childEnvironment.MCPVAL_BEARER_TOKEN = "";
        await writeFile(credentialFile, credential, { mode: 0o600 });
        Object.assign(configuration, { server: { authentication: {
          type: "bearer", tokenRef: { provider: "environment", name: "MCPVAL_ASSESSMENT_TEST_TOKEN" },
        } } });
      }
      if (variant === "secret-binding") {
        const identity = { caseId: "create", pointer: "/id", type: "string" };
        const cases = configuration.validation.categories.tools.assessmentPlan.cases.map(record);
        record(cases[0].ownedIdentity).output = identity;
        for (const item of cases) if (item.bindings) item.bindings = { issue_number: identity };
      }
      if (variant === "identity-switch") {
        const cleanup = configuration.validation.categories.tools.assessmentPlan.cases[4] as Record<string, unknown>;
        const switched = structuredClone(record(record(cleanup.bindings).issue_number));
        switched.pointer = "/parentUrl";
        cleanup.bindings = { issue_number: switched };
      }
      if (variant === "application-error" || variant === "rpc-error") {
        const check = configuration.validation.categories.tools.assessmentPlan.cases[3] as Record<string, unknown>;
        check.expectedOutcome = "ApplicationError";
        delete check.assertion;
      }
      if (variant === "application-error")
        Object.assign(configuration.validation.categories.tools.assessmentPlan.cases[4], { dependsOn: ["create", "verify-updated"] });
      if (variant === "budget") configuration.execution.maxRequests = 5;
      if (variant === "timeout") configuration.execution.timeoutSeconds = 1;
      await writeFile(configurationFile, JSON.stringify(configuration), { mode: 0o600 });
      const fixture = resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assessment.cjs");
      const server = [process.execPath, fixture, state, audit, variant, ...(credential ? [credentialFile] : [])].map(value => JSON.stringify(value)).join(" ");
      const args = ["validate", "--server", server, "--config", configurationFile,
        "--protocol-era", "modern", "--mcpspec", "2026-07-28", "--output", output];
      if (variant === "identity-switch") {
        await assert.rejects(promisify(execFile)(cli, args, { cwd: root, timeout: 15_000, maxBuffer: 1024 * 1024 }),
          error => record(error).code === 64);
        await assert.rejects(access(audit), { code: "ENOENT" });
        return;
      }
      if (variant === "complete") {
        for (const dependency of ["create", "verify-created", "unknown"]) {
          const invalid = structuredClone(configuration);
          Object.assign(invalid.validation.categories.tools.assessmentPlan.cases[0], { dependsOn: [dependency] });
          await writeFile(configurationFile, JSON.stringify(invalid), { mode: 0o600 });
          await assert.rejects(promisify(execFile)(cli, args, { cwd: root, timeout: 15_000, maxBuffer: 1024 * 1024 }),
            error => record(error).code === 64);
          await assert.rejects(access(audit), { code: "ENOENT" });
        }
        await writeFile(configurationFile, JSON.stringify(configuration), { mode: 0o600 });
      }
      let stdout = "";
      const cancelled = ["before-dispatch", "in-flight", "uncertain", "before-cleanup"].includes(variant);
      const nativeCancellation = cancelled && process.platform === "win32";
      const cancelFile = join(root, "console-cancel"), consoleOutput = join(root, "console-output");
      const launchFile = join(root, "console-launch.json");
      if (nativeCancellation) await writeFile(launchFile, JSON.stringify({
        executable: cli, arguments: args, workingDirectory: root, cancelFile, outputFile: consoleOutput,
      }));
      const child = nativeCancellation
        ? spawn("pwsh.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-File",
          resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/windows-assessment-console.ps1"),
          "-LaunchFile", launchFile, ...(ignoreInheritedCtrlC ? ["-IgnoreInheritedCtrlC"] : [])],
          { cwd: root, env: childEnvironment, stdio: ["ignore", "pipe", "pipe"] })
        : spawn(cli, args, { cwd: root, env: childEnvironment, stdio: ["ignore", "pipe", "pipe"] });
      child.stdout.on("data", value => { stdout += String(value); });
      child.stderr.on("data", value => { stdout += String(value); });
      let childClosed = false;
      let spawnError: Error | undefined;
      const ended = new Promise<number | null>(resolveExit => {
        child.once("error", error => { spawnError = error; });
        child.once("close", code => { childClosed = true; resolveExit(code); });
      });
      closeOwnedProcess = async () => {
        if (childClosed) return;
        if (child.pid !== undefined && child.exitCode === null && child.signalCode === null) {
          if (nativeCancellation) await writeFile(cancelFile, "cancel owned process during failed-test cleanup");
          else if (!child.kill("SIGINT")) throw new Error("Could not cancel the owned CLI during test cleanup.");
        }
        if (!childClosed)
          await once(child, "close", { signal: AbortSignal.timeout(40_000) });
      };
      let callsAtCancellation: string[] = [];
      async function auditEntries() {
        try { return (await readFile(audit, "utf8")).trim().split("\n").filter(Boolean).map(line => record(JSON.parse(line))); }
        catch (error) { if ((error as NodeJS.ErrnoException).code === "ENOENT") return []; throw error; }
      }
      async function waitForCancellationBoundary(name: string, reached: () => Promise<boolean>, deadline?: AbortSignal): Promise<void> {
        try {
          await waitFor(async () => {
            if (await reached()) return true;
            if (spawnError) throw spawnError;
            assert.ok(child.exitCode === null && child.signalCode === null, "CLI launcher exited before the boundary.");
            return false;
          }, deadline);
        } catch (error) {
          const nativeOutput = nativeCancellation ? await readFile(consoleOutput, "utf8").catch(outputError => {
            if ((outputError as NodeJS.ErrnoException).code === "ENOENT") return "[Native console output file was not created.]";
            throw outputError;
          }) : "";
          throw new Error(`Saved assessment ${variant}: ${name} was not reached; launcher exit=${child.exitCode}, signal=${child.signalCode}.\n${stdout}${nativeOutput}`,
            { cause: error });
        }
      }
      if (cancelled) {
        await waitForCancellationBoundary("target audit marker", async () => (await auditEntries()).some(entry => variant === "before-dispatch"
          ? entry.method === "tools/list" : entry.call === (variant === "before-cleanup" ? "read-2" : "create")), t.signal);
        callsAtCancellation = (await auditEntries()).map(entry => JSON.stringify(entry));
        if (nativeCancellation) await writeFile(cancelFile, "native Ctrl+C requested");
        else assert.equal(child.kill("SIGINT"), true);
        await waitForCancellationBoundary("durable cancellation record", async () => (await readFile(journal, "utf8")).includes('"kind":"cancelled"'));
        if (variant === "in-flight" || variant === "before-cleanup") {
          await writeFile(audit + ".release", "release owned in-flight response");
        }
      }
      const exit = await ended;
      if (spawnError) throw spawnError;
      if (nativeCancellation) stdout += await readFile(consoleOutput, "utf8");
      const auditAfter = await auditEntries();
      const calls = auditAfter.filter(entry => entry.call).map(entry => entry.call);
      if (cancelled) {
        assert.equal(exit, 124, `Cancellation must complete evidence persistence, not force process termination.\n${stdout}`);
        assert.deepEqual(auditAfter.map(entry => JSON.stringify(entry)), callsAtCancellation,
          "Explicit cancellation must dispatch zero new calls, including verification and cleanup.");
      } else if (variant === "complete" || variant === "delayed-complete" || variant === "application-error" || variant === "secret-unrelated") assert.equal(exit, 0, stdout);
      else assert.notEqual(exit, 0, stdout);
      const bundles = await readdir(output);
      assert.equal(bundles.length, 1, stdout);
      const bundle = join(output, bundles[0]), files = await readdir(bundle);
      const resultFile = files.find(file => file.endsWith("-result.json"));
      assert.ok(resultFile);
      const raw = await readFile(join(bundle, resultFile), "utf8"), result = record(JSON.parse(raw));
      const cases = record(record(result.measurements).toolValidation).assessmentCases;
      assert.ok(Array.isArray(cases) && cases.length === 6);
      const evidence = cases.map(record);
      const coverage = record(result.evidence).coverage;
      assert.ok(Array.isArray(coverage));
      if (variant !== "before-dispatch")
        assert.equal(coverage.filter(item => record(item).layerId === "saved-assessment").length, 6);
      const privateBytes = await readFile(journal, "utf8");
      if (credential) assert.ok(!privateBytes.includes(credential) && !stdout.includes(credential),
        "Runtime-resolved credentials must not enter private recovery material or logs.");
      const records = privateBytes.trim().split("\n").map(line => record(JSON.parse(line)));
      await assertPrivateAssessmentJournal(journal);
      assert.ok(records.some(item => item.kind === "run-terminal"));
      if (["complete", "delayed-complete", "failed-verification", "application-error", "rpc-error", "secret-unrelated"].includes(variant)) {
        assert.deepEqual(calls, ["create", "read-1", "update", "read-2", "cleanup", "read-3"]);
        assert.ok(auditAfter.filter(entry => entry.call && entry.call !== "create").every(entry =>
          entry.issue_number === 731947283601 && entry.owner === "approved-owner" && entry.repo === "approved-repository"),
          "Only the guarded URL number may bind; database ID and returned authority must never route calls.");
        assert.equal(record(JSON.parse(await readFile(state, "utf8"))).state, "closed");
        assert.equal(evidence[0].outstandingCleanup, false);
        assert.equal(evidence[3].outcome, variant === "failed-verification" ? "failed" :
          variant === "rpc-error" ? "inconclusive" : "succeeded");
        if (variant === "complete" || variant === "delayed-complete") {
          const tools = record(record(result.measurements).toolValidation);
          assert.equal(tools.status, "passed");
          assert.equal(tools.toolsDiscovered, 2);
          assert.equal(tools.toolsTestPassed, 2);
          assert.equal(tools.toolsTestFailed, 0);
          assert.ok(Array.isArray(tools.toolResults) && tools.toolResults.length === 2 &&
            tools.toolResults.every(tool => record(tool).executionSuccessful === true && record(tool).status === "passed"));
        }
      } else if (variant === "update-rpc-error") {
        assert.deepEqual(calls, ["create", "read-1", "update"], "An uncertain write must quarantine automatic cleanup despite a prior ownership read.");
        assert.equal(record(JSON.parse(await readFile(state, "utf8"))).value, "owned-private-updated-canary");
        assert.equal(evidence[2].effect, "uncertain");
        assert.equal(evidence[4].effect, "not-dispatched");
        assert.equal(evidence[0].outstandingCleanup, true);
        assert.equal(evidence[0].outcome, "inconclusive");
      } else if (variant === "budget") {
        assert.ok(auditAfter.filter(entry => entry.method).length <= 5, "Cleanup must share the original request budget.");
        assert.ok(!calls.includes("cleanup"));
        assert.equal(evidence[4].effect, "not-dispatched");
        assert.equal(evidence[0].outstandingCleanup, true);
      } else if (variant === "wrong-run-owner") {
        assert.deepEqual(calls, ["create", "read-1"], "A guarded URL is not mutation authority without matching run-owner read-back.");
        assert.equal(evidence[1].outcome, "failed");
        assert.equal(evidence[0].outstandingCleanup, true);
      } else if (variant === "catalog-with-binding-failure") {
        assert.deepEqual(calls, ["create"]);
        assert.equal(auditAfter.filter(item => item.method === "tools/call").length, 1);
        assert.equal(evidence[0].outstandingCleanup, true);
        assert.equal(evidence[0].outcome, "inconclusive");
        const tools = record(record(result.measurements).toolValidation);
        assert.equal(tools.toolsDiscovered, 3);
        assert.ok(Array.isArray(tools.toolResults));
        assert.equal(tools.toolResults.length, 3);
        const entries = tools.toolResults.map(record);
        const write = entries.find(tool => tool.toolName === "issue_write");
        assert.ok(write);
        assert.equal(write.executionSuccessful, true, "A later unexecuted case must not erase the completed create.");
        assert.equal(write.metadataValid, true);
        assert.equal(write.status, "inconclusive", "The overall required work is still incomplete.");
        assert.deepEqual(write.recordedCalls, { dispatched: 1, completedSuccessfully: 1,
          completedWithApplicationError: 0, timingSampleCount: 1, otherOrUnconfirmed: 0 });
        const unselected = entries.find(tool => tool.toolName === "unselected_read");
        assert.ok(unselected);
        assert.equal(unselected.status, "skipped");
        assert.equal(unselected.metadataInspected, true);
        assert.equal(unselected.executionSuccessful, false);
        assert.match(JSON.stringify(unselected.issues), /outside the selected identities/);
        const report = files.find(file => file.endsWith("-report.html"));
        assert.ok(report);
        assert.match(await readFile(join(bundle, report), "utf8"), /Saved-plan tool calls: 1 dispatched; 1 completed successfully/);
      } else if (variant === "invalid-binding" || variant.startsWith("url-") || variant === "secret-binding" || variant === "malformed-text" || variant === "timeout") {
        assert.deepEqual(calls, ["create"]);
        assert.equal(evidence[0].outstandingCleanup, true);
        if (variant === "invalid-binding" || variant.startsWith("url-")) {
          assert.equal(evidence[0].outcome, "inconclusive");
          assert.equal(evidence[0].bindingFailure, variant === "invalid-binding" ? "unexpectedTypeOrSize" :
            variant === "url-wrong-origin" || variant === "url-wrong-prefix" ? "urlNotAdmitted" : "invalidUrlInteger");
          assert.match(String(evidence[0].summary), /required output binding/);
        }
        if (variant === "timeout") {
          assert.equal(evidence[0].effect, "uncertain");
          assert.equal(evidence[0].outcome, "inconclusive");
          assert.notEqual(record(result.run).terminationOutcome, "cancelled");
        }
      } else {
        assert.equal(record(result.run).terminationOutcome, "cancelled", stdout);
        assert.equal(evidence[0].outstandingCleanup, variant !== "before-dispatch");
        assert.equal(evidence[0].effect, variant === "before-dispatch" ? "not-dispatched" :
          variant === "uncertain" ? "uncertain" : "target-reported-completed");
      }
      for (const file of files) {
        const publicText = await readFile(join(bundle, file), "utf8");
        if (credential) assert.ok(!publicText.includes(credential), "No validator artifact may contain a runtime credential.");
        assert.ok(!publicText.includes("991827364512345") && !publicText.includes("731947283601") && !publicText.includes(String(records[0].runOwner)) &&
          !publicText.includes("owned-private-argument-canary") && !publicText.includes("owned-private-updated-canary"),
          "Private returned identity and run marker must not appear in shareable artifacts.");
      }
      if (variant !== "before-dispatch") {
        const reportName = files.find(file => file.endsWith("-report.html"));
        assert.ok(reportName);
        const human = await readFile(join(bundle, reportName), "utf8");
        assert.match(human, /outstanding cleanup/i);
        assert.match(human, /Recovery requires separate approval/i);
      }
      const restartAudit = await readFile(audit, "utf8");
      if (variant === "uncertain") {
        const recoveredReport = join(root, "offline-recovery.html");
        await promisify(execFile)(cli, ["report", "--input", join(bundle, resultFile), "--format", "html", "--output", recoveredReport],
          { cwd: root, timeout: 15_000, maxBuffer: 1024 * 1024 });
        assert.match(await readFile(recoveredReport, "utf8"), /effect is uncertain/i);
        assert.equal(await readFile(audit, "utf8"), restartAudit, "Offline reporting is never recovery execution authority.");
      }
      await assert.rejects(promisify(execFile)(cli, args, { cwd: root, env: childEnvironment, timeout: 15_000, maxBuffer: 1024 * 1024 }));
      assert.equal(await readFile(audit, "utf8"), restartAudit, "Restart must not replay or clean up from an existing journal.");
      assert.equal(await readFile(journal, "utf8"), privateBytes, "Restart must preserve original durable recovery material.");
    }
  });
}

test("Actual CLI saved operator assertion detects change, missing evidence and comparable recovery", { timeout: 120_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli, "A freshly built or installed CLI is required.");
  const evidenceDirectory = process.env.MCPVAL_ASSERTION_EVIDENCE_DIRECTORY;
  if (evidenceDirectory) {
    assert.ok(isAbsolute(evidenceDirectory));
    await mkdir(evidenceDirectory, { recursive: true });
  }
  const root = await mkdtemp(join(evidenceDirectory ?? tmpdir(), "mcpval-assertion-journey-"));
  try {
    for (const file of ["mcp-fixture-assertion.cjs", "mcp-fixture-runtime.cjs"])
      await copyFile(resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers", file), join(root, file));
    const state = join(root, "fixture-state.json"), audit = join(root, "methods.jsonl");
    const configurationFile = join(root, "private-config.json");
    const secret = "owned-private-expected-value-canary";
    const configuration = ownedAssertionConfiguration(secret);
    await writeFile(configurationFile, JSON.stringify(configuration), { mode: 0o600 });
    const privateBytes = await readFile(configurationFile);
    const server = `${JSON.stringify(process.execPath)} ${JSON.stringify(join(root, "mcp-fixture-assertion.cjs"))} --state-file ${JSON.stringify(state)} --audit-methods ${JSON.stringify(audit)}`;
    const receipts: Record<string, unknown>[] = [];
    async function run(label: string, value: Record<string, unknown>, expectedExit: number, baseline?: string) {
      await writeFile(state, JSON.stringify(value));
      const beforeAudit = (await readdir(root)).includes("methods.jsonl")
        ? (await readFile(audit, "utf8")).trim().split("\n").length : 0;
      const output = join(root, label);
      const args = ["validate", "--server", server, "--config", configurationFile,
        "--protocol-era", "modern", "--mcpspec", "2026-07-28", "--output", output];
      if (baseline) args.push("--baseline", baseline);
      let exit = 0, consoleOutput = "";
      try {
        const completed = await promisify(execFile)(cli, args, { cwd: root, timeout: 30_000, maxBuffer: 1024 * 1024 });
        consoleOutput = completed.stdout;
      } catch (error) {
        assert.equal(typeof record(error).code, "number");
        exit = Number(record(error).code);
        consoleOutput = `${record(error).stdout ?? ""}\n${record(error).stderr ?? ""}`;
      }
      assert.equal(exit, expectedExit, consoleOutput);
      const observedMethods = (await readFile(audit, "utf8")).trim().split("\n").slice(beforeAudit)
        .map(line => record(JSON.parse(line)).method);
      assert.equal(observedMethods.filter(method => method === "tools/call").length, 1,
        "The assertion must consume the existing admitted call, not trigger an additional invocation.");
      const bundle = join(output, (await readdir(output))[0]), files = await readdir(bundle);
      const resultName = files.find(name => name.endsWith("-result.json"));
      const htmlName = files.find(name => name.endsWith("-report.html"));
      assert.ok(resultName && htmlName);
      const path = join(bundle, resultName), raw = await readFile(path, "utf8");
      const result = record(JSON.parse(raw));
      const declarations = record(result.evidence).coverage;
      assert.ok(Array.isArray(declarations));
      const assertion = declarations.map(record).filter(item => item.layerId === "operator-result-assertions");
      assert.equal(assertion.length, 1);
      const claims = record(result.assurance).claims;
      assert.ok(Array.isArray(claims));
      const claim = claims.map(record).find(item => item.subject === assertion[0].scope);
      assert.ok(claim && Array.isArray(claim.evidenceIds) && claim.evidenceIds.length > 0);
      assert.equal(claim.authority, "providerPolicy");
      assert.equal(claim.dimension, "operations");
      assert.equal(record(record(record(result.assurance).assessments).coreConformance).status, "incomplete");
      const html = await readFile(join(bundle, htmlName), "utf8");
      assert.ok(html.includes("Operator result assertion"));
      assert.ok(html.includes(String(claim.evidenceIds[0])));
      if (expectedExit === 1 && assertion[0].outcome === "failed") {
        const policy = record(result.policyDecision);
        assert.ok(Array.isArray(policy.blockingClaimIds) && policy.blockingClaimIds.includes(claim.claimId));
        assert.match(html, /Inventory policy requirements not met/);
        assert.match(html, /class="decision-reason">Operator result assertion/);
        const nextAction = html.match(/class="next-action-summary">([^<]+)</)?.[1];
        assert.ok(nextAction?.includes("target maintainer"), "The assertion correction must lead unrelated collection advice.");
      }
      for (const file of files.filter(name => /\.(json|html|md|xml)$/.test(name))) {
        const text = await readFile(join(bundle, file), "utf8");
        assert.ok(!text.includes(secret) && !text.includes("owned-private-changed-value-canary"), file);
        assert.ok(!text.includes("/structuredContent/value"), "Private assertion pointer must not be persisted.");
      }
      if (baseline) assert.equal(record(result.baselineComparison).isComparable, true);
      receipts.push({ label, exit, assertionOutcome: assertion[0].outcome, claimId: claim.claimId, resultPath: path, htmlPath: join(bundle, htmlName) });
      return { result, assertion: assertion[0], claim, path };
    }

    const firstWrong = await run("first-wrong", { mode: "complete", value: "owned-private-changed-value-canary" }, 1);
    assert.equal(firstWrong.assertion.outcome, "failed");
    const firstIncomplete = await run("first-incomplete", { mode: "input-required" }, 1);
    assert.equal(firstIncomplete.assertion.outcome, "inconclusive");
    assert.equal(record(firstIncomplete.result.policyDecision).passed, false);
    assert.ok(Array.isArray(record(firstIncomplete.result.policyDecision).blockingClaimIds));
    const privateRpcError = await run("private-rpc-error", { mode: "rpc-error", value: secret }, 1);
    assert.equal(privateRpcError.assertion.outcome, "inconclusive");
    const probe = record(privateRpcError.assertion.probeContext);
    assert.equal(probe.method, "tools/call");
    assert.equal(typeof probe.requestId, "string");
    assert.equal(probe.reason, null);
    assert.deepEqual(probe.metadata, {});
    const baseline = await run("baseline", { mode: "complete", value: secret }, 0);
    assert.equal(baseline.assertion.outcome, "succeeded");
    const matching = await run("matching", { mode: "complete", value: secret }, 0, baseline.path);
    assert.equal(record(matching.result.baselineComparison).isRegression, false);
    const changed = await run("changed", { mode: "complete", value: "owned-private-changed-value-canary" }, 1, baseline.path);
    assert.equal(changed.assertion.outcome, "failed");
    const stillWrong = await run("still-wrong", { mode: "complete", value: "owned-private-changed-value-canary" }, 1, changed.path);
    assert.equal(stillWrong.assertion.outcome, "failed", "A failing baseline must not waive the saved assertion.");
    const missing = await run("missing-value", { mode: "complete" }, 1, baseline.path);
    assert.equal(missing.assertion.outcome, "failed");
    assert.match(String(missing.assertion.reason), /value is missing/);
    const unavailable = await run("incomplete", { mode: "input-required" }, 1, changed.path);
    assert.equal(unavailable.assertion.outcome, "inconclusive");
    assert.match(String(unavailable.assertion.reason), /client input/);
    assert.deepEqual(record(unavailable.result.baselineComparison).resolvedNonSuccessClaimIds, []);
    const restored = await run("restored", { mode: "complete", value: secret }, 0, changed.path);
    assert.equal(restored.assertion.outcome, "succeeded");
    const recovered = record(restored.result.baselineComparison).resolvedNonSuccessClaimIds;
    assert.ok(Array.isArray(recovered) && recovered.includes(changed.claim.claimId));
    assert.equal(restored.claim.claimId, baseline.claim.claimId);
    assert.deepEqual(await readFile(configurationFile), privateBytes, "The same private configuration must survive every rerun unchanged.");

    const invalidConfiguration = join(root, "invalid-config.json");
    const invalid = structuredClone(configuration);
    invalid.validation.categories.tools.customScenarios[0].resultAssertion.pointer = "#/invalid";
    await writeFile(invalidConfiguration, JSON.stringify(invalid), { mode: 0o600 });
    const before = await readFile(audit, "utf8");
    await assert.rejects(promisify(execFile)(cli, ["validate", "--server", server, "--config", invalidConfiguration],
      { cwd: root, timeout: 10_000, maxBuffer: 128 * 1024 }),
    error => record(error).code === 64 && /ResultAssertion.Pointer/.test(`${record(error).stdout ?? ""}${record(error).stderr ?? ""}`));
    assert.equal(await readFile(audit, "utf8"), before, "Invalid assertion configuration must not contact the target.");
    const legacy = {
      ...configuration, validation: { categories: { ...configuration.validation.categories,
        tools: { ...configuration.validation.categories.tools,
          customScenarios: [{ toolName: "get_counter", parameters: {} }] },
      } },
    };
    const legacyFile = join(root, "without-assertion.json"), legacyOutput = join(root, "without-assertion");
    await writeFile(legacyFile, JSON.stringify(legacy), { mode: 0o600 });
    await writeFile(state, JSON.stringify({ mode: "complete", value: "owned-private-changed-value-canary" }));
    await promisify(execFile)(cli, ["validate", "--server", server, "--config", legacyFile,
      "--protocol-era", "modern", "--mcpspec", "2026-07-28", "--output", legacyOutput],
    { cwd: root, timeout: 30_000, maxBuffer: 1024 * 1024 });
    const legacyBundle = join(legacyOutput, (await readdir(legacyOutput))[0]);
    const legacyResultFile = (await readdir(legacyBundle)).find(name => name.endsWith("-result.json"));
    assert.ok(legacyResultFile);
    const legacyResult = record(JSON.parse(await readFile(join(legacyBundle, legacyResultFile), "utf8")));
    const legacyCoverage = record(legacyResult.evidence).coverage;
    assert.ok(Array.isArray(legacyCoverage) && !legacyCoverage.some(item => record(item).layerId === "operator-result-assertions"));
    await writeFile(join(root, "journey-receipt.json"), JSON.stringify({
      cases: receipts, privateConfigurationUnchanged: true, invalidConfigurationExit: 64, unchangedScenarioExit: 0,
    }, null, 2));
  } finally {
    if (!evidenceDirectory) await rm(root, { recursive: true, force: true });
  }
});

for (const variant of ["positive", "modern", "failure", "missing", "exact-input-conflict"] as const) {
  test(`Actual native CLI contract without official inputs: ${variant}`, { timeout: 60_000 }, async () => {
    const cli = process.env.MCPVAL_INTEGRATION_CLI;
    assert.ok(cli, "A freshly built CLI is required.");
    const root = await mkdtemp(join(tmpdir(), "mcpval-native-"));
    try {
      const fixture = variant === "failure" ? "mcp-fixture-partial.cjs" :
        variant === "modern" ? "mcp-fixture-modern.cjs" : "mcp-fixture-compliant.cjs";
      for (const file of [fixture, "mcp-fixture-runtime.cjs"])
        await copyFile(resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers", file), join(root, file));
      const audit = join(root, "methods.jsonl");
      const server = `${JSON.stringify(process.execPath)} ${fixture} --audit-methods ${JSON.stringify(audit)}`;
      const configFile = join(root, "config.json");
      await writeFile(configFile, JSON.stringify({
        validation: { categories: {
          protocol: { testJsonRpcCompliance: variant !== "missing" },
          ...(variant === "exact-input-conflict" ? { tools: { customScenarios: [
            { toolName: "echo", parameters: { message: "private-preflight-canary" } },
          ] } } : {}),
        } },
        testExecution: { globalTimeoutMinutes: 1 },
      }));
      let exitCode = 0;
      let diagnostics = "";
      try {
        await promisify(execFile)(cli, ["validate", "--server", server, "--config", configFile,
          "--assurance", "native", "--mode", "standard", "--access", "public",
          "--protocol-era", variant === "modern" ? "modern" : "legacy",
          "--mcpspec", variant === "modern" ? "2026-07-28" : "2025-11-25",
          "--max-requests", "1000", "--max-concurrency", "2", "--timeout", "10",
          "--output", join(root, "reports")], { cwd: root, timeout: 45_000, maxBuffer: 1024 * 1024 });
      } catch (error) {
        const code = record(error).code;
        assert.ok(typeof code === "number", "Execution must produce a numeric CLI exit, not a harness timeout.");
        exitCode = code;
        const stderr = record(error).stderr, stdout = record(error).stdout;
        diagnostics = [stderr, stdout].filter(value => typeof value === "string").join("\n");
      }
      if (variant === "exact-input-conflict") {
        assert.equal(exitCode, 64, diagnostics);
        assert.match(diagnostics, /Exact operation\/input selection/);
        assert.match(diagnostics, /--assurance inventory/);
        assert.ok(!diagnostics.includes("private-preflight-canary"));
        await assert.rejects(access(audit), { code: "ENOENT" });
        const planOutput = await promisify(execFile)(cli, ["validate", "--server", server, "--config", configFile,
          "--assurance", "native", "--mode", "standard", "--dry-run", "--output-format", "json"],
        { cwd: root, timeout: 10_000, maxBuffer: 1024 * 1024 });
        const plan = record(record(JSON.parse(planOutput.stdout)).result);
        assert.ok(Array.isArray(plan.preparationErrors) &&
          plan.preparationErrors.some(message => String(message).includes("Exact operation/input selection")));
        await assert.rejects(access(audit), { code: "ENOENT" });
        return;
      }
      assert.equal(exitCode, variant === "failure" ? 1 : variant === "missing" ? 2 : 0, diagnostics);
      const bundleNames = await readdir(join(root, "reports"));
      assert.equal(bundleNames.length, 1);
      const bundle = join(root, "reports", bundleNames[0]);
      const resultName = (await readdir(bundle)).find(name => name.endsWith("-result.json"));
      assert.ok(resultName);
      const result = record(JSON.parse(await readFile(join(bundle, resultName), "utf8")));
      const assurance = record(result.assurance), assessments = record(assurance.assessments);
      const native = record(assessments.nativeAssessment);
      assert.equal(native.name, "mcpval.native-selected-scope");
      assert.equal(native.revision, "1.0.0");
      assert.equal(native.status, variant === "failure" ? "issuesFound" : variant === "missing" ? "incomplete" : "satisfied");
      assert.equal(record(assurance.profile).certificateEligible, false);
      assert.notEqual(record(assurance.certificateEligibility).status, "eligible");
      assert.notEqual(record(assessments.externalConformance).verificationStatus, "verified");
      assert.ok(Array.isArray(native.requiredScopes) && native.requiredScopes.length >= 4);
      for (const [suffix, schemaVersion] of [["-audit.json", "2.7.0"], ["-profile-summary.json", "2.2.0"]]) {
        const artifactName = (await readdir(bundle)).find(name => name.endsWith(suffix));
        assert.ok(artifactName, `Missing native companion artifact ${suffix}`);
        const artifact = record(JSON.parse(await readFile(join(bundle, artifactName), "utf8")));
        assert.equal(artifact.documentSchemaVersion, schemaVersion);
        assert.equal(artifact.nativeAssessmentStatus, native.status);
        assert.equal(artifact.nativeAssessmentRevision, native.revision);
      }
      if (variant === "positive" || variant === "modern") {
        assert.equal(record(assessments.coreConformance).status, "incomplete");
        assert.deepEqual(native.missingScopes, []);
        const observed = (await readFile(audit, "utf8")).trim().split("\n").map(line => record(JSON.parse(line)).method);
        for (const method of ["tools/list", "tools/call", "resources/read", "prompts/get"])
          assert.ok(observed.includes(method), `Native positive control did not execute ${method}.`);
        if (variant === "modern") {
          assert.ok(observed.includes("server/discover"));
          assert.ok(!observed.includes("initialize"), "Modern qualification must not silently use legacy initialization.");
          assert.ok(Array.isArray(assurance.claims));
          const lifecycle = assurance.claims.map(record).filter(claim =>
            record(claim.metadata).ruleId === "MCP.PROTOCOL.FEATURE.REMOVED");
          assert.equal(lifecycle.length, 3);
          const incomplete = record(assessments.coreConformance).incompleteClaimIds;
          assert.ok(Array.isArray(incomplete));
          for (const claim of lifecycle) {
            assert.equal(claim.outcome, "notApplicable");
            assert.equal(claim.applicability, "notApplicable");
            assert.equal(record(claim.source).revision, "2026-07-28");
            assert.ok(!incomplete.includes(claim.claimId));
          }
        }
      } else if (variant === "missing") {
        assert.ok(Array.isArray(native.missingScopes) && native.missingScopes.some(item => record(item).scope === "json-rpc"));
      }
    } finally {
      await rm(root, { recursive: true, force: true });
    }
  });
}

test("Actual wrapper forwards native exact-input preflight refusal without a successful result", { timeout: 30_000 }, async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli, "A freshly built CLI is required.");
  const root = await realpath(await mkdtemp(join(tmpdir(), "mcpval-preflight-wrapper-")));
  const workspace = join(root, "workspace"), approvals = join(root, "approvals");
  await mkdir(workspace, { mode: 0o700 });
  await mkdir(approvals, { mode: 0o700 });
  const target = "https://example.test/mcp";
  await writeFile(join(approvals, "native.json"), JSON.stringify({
    execution: { mode: "standard" },
    validation: { categories: { tools: { customScenarios: [
      { toolName: "echo", parameters: { message: "private-preflight-canary" } },
    ] } } },
  }), { mode: 0o600 });
  await writeFile(join(approvals, "preflight-context.json"), JSON.stringify({
    schemaVersion: 1, target, access: "public", assurance: "native",
    configurationFile: "native.json", validationId: "preflight-test-run",
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  }), { mode: 0o600 });
  const client = new Client({ name: "mcpval-preflight-test", version: "1" });
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [process.env.MCPVAL_INTEGRATION_SERVER ?? join(packageRoot, "dist/index.js")],
    cwd: workspace, stderr: "pipe",
    env: {
      ...runtimeEnvironment(), PATH: process.env.PATH ?? "", HOME: root, DOTNET_CLI_HOME: root,
      TMPDIR: root, TMP: root, TEMP: root,
      [config.cliPathEnvVar]: resolve(cli), MCPVAL_CONTEXT_DIRECTORY: approvals,
    },
  });
  try {
    await client.connect(transport);
    const result = await client.callTool({
      name: "validate", arguments: { server: target, access: "public", assurance: "native", contextId: "preflight-context" },
    });
    assert.equal(result.isError, true);
    assert.equal(result.structuredContent?.exitCode, 64);
    assert.ok(!result.structuredContent?.result);
    const serialized = JSON.stringify(result);
    assert.match(serialized, /Exact operation\/input selection/);
    assert.ok(!serialized.includes("private-preflight-canary"));
  } finally {
    await client.close();
    await transport.close();
    await rm(root, { recursive: true, force: true });
  }
});

test("Actual CLI help uses the execution command surface without reading config or launching targets", async () => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli, "A freshly built CLI is required.");
  const root = await mkdtemp(join(tmpdir(), "mcpval-help-contract-"));
  try {
    const manifestOutput = await promisify(execFile)(cli, ["config-schema", "--commands"],
      { cwd: root, timeout: 10_000, maxBuffer: 128 * 1024 });
    const manifest = record(JSON.parse(manifestOutput.stdout));
    assert.equal(manifest.documentType, "mcpval.command-manifest");
    assert.ok(Array.isArray(manifest.commands));
    assert.ok(Array.isArray(manifest.rootOptions));
    const rootHelp = await promisify(execFile)(cli, ["--help"], { cwd: root, timeout: 10_000 });
    for (const item of manifest.rootOptions) {
      const option = record(item);
      assert.ok(typeof option.name === "string" && rootHelp.stdout.includes(option.name));
    }
    assert.ok(manifest.rootOptions.some(item => record(item).name === "--version"));
    for (const [command, options] of [
      ["validate", ["--identity-baseline", "--validation-id", "--max-requests", "--allow-origin"]],
      ["health-check", ["--protocol-era", "--max-requests", "--allow-origin"]],
      ["discover", ["--protocol-era", "--max-requests", "--allow-origin"]],
      ["report", ["--output", "--report-detail"]],
      ["config-schema", ["--commands"]]
    ] as const) {
      const { stdout } = await promisify(execFile)(cli, [command, "--config", join(root, "does-not-exist.json"), "--help"],
        { cwd: root, timeout: 10_000, maxBuffer: 128 * 1024 });
      for (const option of options) assert.ok(stdout.includes(option), `${command} help omitted ${option}`);
      const description = record(manifest.commands.find(item => record(item).name === command));
      assert.ok(Array.isArray(description.options));
      for (const item of description.options) {
        const option = record(item);
        assert.ok(typeof option.name === "string" && stdout.includes(option.name), `${command} manifest advertises an absent help option`);
        assert.notEqual(option.name, "--version", "Root-only version must not be advertised on subcommands");
        if (option.name === "--token") {
          assert.equal(option.secrecy, "transient-secret");
          assert.equal(option.defaultValue, null);
        }
      }
    }
    assert.deepEqual(await readdir(root), []);
  } finally { await rm(root, { recursive: true, force: true }); }
});

for (const variant of ["collected", "plan-only", "performance-threshold", "operator-assertion", "preflight-conflict"]) {
test(`Actual Action publishes typed ${variant} outputs while preserving default human output`, { timeout: 60_000 }, async () => {
  const dryRun = variant === "plan-only";
  const performanceFailure = variant === "performance-threshold";
  const assertionFailure = variant === "operator-assertion";
  const preflightConflict = variant === "preflight-conflict";
  const expectedFailure = performanceFailure || assertionFailure || preflightConflict;
  const expectedExit = preflightConflict ? 64 : expectedFailure ? 1 : 0;
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli, "A freshly built CLI is required.");
  const actionRoot = resolve(packageRoot, "..");
  const action = record(parseYaml(await readFile(join(actionRoot, "action.yml"), "utf8")));
  const steps = record(action.runs).steps;
  assert.ok(Array.isArray(steps));
  const validation = record(steps.find(item => record(item).name === "Run MCP validation"));
  const root = await mkdtemp(join(tmpdir(), "mcpval-action-real-cli-"));
  try {
    const bin = join(root, "bin");
    await mkdir(bin);
    await writeFile(join(bin, "mcpval"), '#!/usr/bin/env bash\nexec "$MCPVAL_ACTUAL_CLI" "$@"\n', { mode: 0o755 });
    const script = join(root, "validate.sh");
    assert.equal(typeof validation.run, "string");
    await writeFile(script, String(validation.run));
    const fixture = resolve(actionRoot, "Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-compliant.cjs");
    const auditMethods = join(root, "fixture-methods.jsonl");
    const inputs: Record<string, string> = Object.fromEntries(Object.entries(record(action.inputs))
      .map(([name, value]) => [name, String(record(value).default ?? "")]));
    Object.assign(inputs, {
      server: `${JSON.stringify(process.execPath)} ${JSON.stringify(fixture)} --audit-methods ${JSON.stringify(auditMethods)}${performanceFailure ? " --catalog-delay-ms 30" : ""}`,
      "output-dir": join(root, "artifacts"), "protocol-era": "legacy", "github-summary": "false", "github-annotations": "false",
      "dry-run": String(dryRun)
    });
    if (performanceFailure) {
      const configuration = join(root, "performance.json");
      await writeFile(configuration, JSON.stringify({
        validation: { categories: { performance: { testConcurrentRequests: false, responseTimeThresholdMs: 1 } } },
      }));
      Object.assign(inputs, { "config-file": configuration, assurance: "native", mode: "standard",
        mcpspec: "2025-11-25", "max-requests": "1000" });
    }
    if (assertionFailure) {
      const configuration = join(root, "assertion.json"), state = join(root, "fixture-state.json");
      await writeFile(configuration, JSON.stringify(ownedAssertionConfiguration(42)), { mode: 0o600 });
      await writeFile(state, JSON.stringify({ mode: "complete", value: 41 }));
      const assertionFixture = resolve(actionRoot, "Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assertion.cjs");
      Object.assign(inputs, { "config-file": configuration, assurance: "inventory", mode: "standard",
        "protocol-era": "modern", mcpspec: "2026-07-28",
        server: `${JSON.stringify(process.execPath)} ${JSON.stringify(assertionFixture)} --state-file ${JSON.stringify(state)}` });
    }
    if (preflightConflict) {
      const configuration = join(root, "conflict.json");
      await writeFile(configuration, JSON.stringify({
        validation: { categories: { tools: { customScenarios: [
          { toolName: "echo", parameters: { message: "private-preflight-canary" } },
        ] } } },
      }), { mode: 0o600 });
      Object.assign(inputs, { "config-file": configuration, assurance: "native", mode: "standard" });
    }
    const environment: NodeJS.ProcessEnv = {
      ...runtimeEnvironment(),
      PATH: `${bin}${delimiter}${process.env.PATH ?? ""}`, HOME: root, DOTNET_CLI_HOME: root,
      TMPDIR: root, TEMP: root, TMP: root, DOTNET_NOLOGO: "1", DOTNET_CLI_TELEMETRY_OPTOUT: "1",
      GITHUB_OUTPUT: join(root, "github-output"), GITHUB_ACTION_PATH: actionRoot, MCPVAL_ACTUAL_CLI: resolve(cli)
    };
    for (const [name, expression] of Object.entries(record(validation.env))) {
      const match = /^\$\{\{\s*inputs\.([a-z-]+)\s*\}\}$/.exec(String(expression));
      assert.ok(match);
      environment[name] = inputs[match[1]];
    }
    const bash = process.platform === "win32" ? join(process.env.ProgramFiles ?? "C:\\Program Files", "Git", "bin", "bash.exe") : "bash";
    let execution: { stdout: string };
    try {
      execution = await promisify(execFile)(bash, [script.replaceAll("\\", "/")],
        { cwd: root, env: environment, timeout: 45_000, maxBuffer: 1024 * 1024 });
      assert.equal(expectedFailure, false);
    } catch (error) {
      if (!expectedFailure) throw error;
      assert.equal(record(error).code, expectedExit);
      assert.equal(typeof record(error).stdout, "string");
      execution = { stdout: String(record(error).stdout) };
    }
    assert.ok(execution.stdout.includes("Running mcpval validation"));
    assert.ok(!execution.stdout.includes('"documentType":"mcpval.cli-result"'));
    if (dryRun) assert.ok(execution.stdout.includes("Dry run complete. No requests were sent."));
    else if (!preflightConflict) {
      assert.match(execution.stdout, performanceFailure ? /Assurance NATIVE:.*operations=NotReady/ :
        /Assurance INVENTORY: core=[A-Za-z]+, security=[A-Za-z]+, operations=[A-Za-z]+/);
    }
    const outputs = Object.fromEntries((await readFile(environment.GITHUB_OUTPUT!, "utf8")).trim().split("\n").map(line => {
      const separator = line.indexOf("=");
      return [line.slice(0, separator), line.slice(separator + 1)];
    }));
    assert.equal(outputs["exit-code"], String(expectedExit));
    if (preflightConflict) {
      assert.equal(outputs["artifact-state"], "missing");
      assert.equal(outputs["result-path"], "");
      assert.ok(!execution.stdout.includes("private-preflight-canary"));
      await assert.rejects(access(auditMethods), { code: "ENOENT" });
      return;
    }
    assert.equal(outputs["artifact-state"], dryRun ? "plan-only" : "published");
    if (dryRun) {
      assert.equal(outputs["result-path"], "");
      await assert.rejects(access(auditMethods), { code: "ENOENT" });
      assert.ok((await readdir(outputs["invocation-directory"])).some(name => name.endsWith("-audit.json")));
      return;
    }
    const result = record(JSON.parse(await readFile(outputs["result-path"], "utf8")));
    assert.equal(outputs["validation-id"], record(result.run).validationId);
    assert.equal(outputs["target-identity-sha256"], record(result.run).targetIdentitySha256);
    assert.equal(outputs["policy-passed"], String(record(result.policyDecision).passed));
    if (performanceFailure) {
      assert.equal(outputs["policy-passed"], "false");
      const performance = record(record(result.measurements).performanceTesting);
      assert.equal(performance.status, "failed");
      assert.equal(record(performance.throughput).meetsPerformanceTargets, false);
    } else if (assertionFailure) {
      assert.equal(outputs["policy-passed"], "false");
      const tools = record(record(result.measurements).toolValidation).toolResults;
      assert.ok(Array.isArray(tools));
      const tool = record(tools[0]);
      assert.equal(tool.executionSuccessful, true);
      assert.equal(record(tool.resultAssertion).outcome, "failed");
      const blocking = record(result.policyDecision).blockingClaimIds;
      assert.ok(Array.isArray(blocking) && blocking.length === 1);
    } else {
      assert.equal(record(record(record(result.run).capabilitySnapshot).payload).toolInvocationAttempted, false);
      await assertSafeMethodAudit(auditMethods);
    }
  } finally { await rm(root, { recursive: true, force: true }); }
});
}

for (const [termination, canonicalTemp] of [
  ["request-cancellation", false],
  ["request-cancellation", true],
  ["host-shutdown", false],
] as const) {
test(`SDK wrapper actual CLI and owned fixture: ${termination}${canonicalTemp ? " (canonical temp root)" : ""}`, { timeout: 120_000 }, async context => {
  const cli = process.env.MCPVAL_INTEGRATION_CLI;
  assert.ok(cli, "Set MCPVAL_INTEGRATION_CLI to the freshly built CLI apphost; this integration gate does not skip missing prerequisites.");
  await access(cli);
  const fixture = resolve(packageRoot, "../Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-compliant.cjs");
  await access(fixture);
  const root = await mkdtemp(join(canonicalTemp ? await realpath(tmpdir()) : tmpdir(), "mcpval-real-cli-integration-"));
  const artifactRoot = termination === "request-cancellation"
    ? await realpath(await mkdtemp(join(tmpdir(), "mcpval-retained-integration-")))
    : undefined;
  const lifecycle = new AbortController();
  const operationSignal = AbortSignal.any([context.signal, lifecycle.signal]);
  const client = new Client({ name: "mcpval-integration", version: "1" });
  const environment: Record<string, string> = {
    ...runtimeEnvironment(),
    PATH: process.env.PATH ?? "",
    HOME: root, DOTNET_CLI_HOME: root, TMPDIR: root, TMP: root, TEMP: root,
    USERPROFILE: root, APPDATA: join(root, "AppData", "Roaming"), LOCALAPPDATA: join(root, "AppData", "Local"),
    HOMEDRIVE: process.platform === "win32" ? parse(root).root.slice(0, 2) : "/",
    HOMEPATH: process.platform === "win32" ? root.slice(2) : root,
    DOTNET_NOLOGO: "1", DOTNET_CLI_TELEMETRY_OPTOUT: "1",
    [config.cliPathEnvVar]: resolve(cli),
    [config.localExecution.environmentVariable]: "true",
  };
  if (artifactRoot) environment.MCPVAL_ARTIFACT_DIRECTORY = artifactRoot;
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [process.env.MCPVAL_INTEGRATION_SERVER ?? join(packageRoot, "dist/index.js")],
    cwd: root, env: environment, stderr: "pipe",
  });
  const audit = join(root, "fixture-methods.jsonl");
  const processAudit = join(root, "fixture-processes.jsonl");
  let ownedWrapperPid: number | null = null;
  let targetCommandIssued = false;
  const server = `${JSON.stringify(process.execPath)} ${JSON.stringify(fixture)} --audit-methods ${JSON.stringify(audit)} --audit-processes ${JSON.stringify(processAudit)}`;
  const waitForOwnedExit = () => waitFor(async () => {
    let rows: string;
    try { rows = await readFile(processAudit, "utf8"); }
    catch (error) { if ((error as NodeJS.ErrnoException).code === "ENOENT") return false; throw error; }
    return rows.trim().split("\n").every(line => {
      const observed = record(JSON.parse(line));
      return !isAlive(observed.pid) && !isAlive(observed.parentPid);
    });
  });
  try {
    await assert.rejects(promisify(execFile)(cli, ["validate", "--server", server, "--mode", "standard", "--protocol-era", "legacy"], {
      cwd: root, env: environment, timeout: 10_000,
    }), error => {
      const failed = error as Error & { code?: number; stdout?: string; stderr?: string };
      return failed.code === 64 && /Comprehensive assessment requires/.test(`${failed.stdout ?? ""}${failed.stderr ?? ""}`);
    });
    await assert.rejects(access(processAudit), error => (error as NodeJS.ErrnoException).code === "ENOENT");
    await client.connect(transport);
    ownedWrapperPid = transport.pid;
    const surface = await client.listTools();
    assert.ok(surface.tools.some(tool => tool.name === "validate"));
    assert.ok(surface.tools.some(tool => tool.name === "health_check"));
    targetCommandIssued = true;
    const health = await client.callTool({ name: "health_check", arguments: { server, protocolEra: "legacy" } }, undefined, { timeout: 60_000, signal: operationSignal });
    assert.equal(record(health.structuredContent).exitCode, 0);
    assert.equal(health.isError, false);
    const healthEvidence = record(record(health.structuredContent).result);
    assert.equal(healthEvidence.isHealthy, true);
    assert.equal(healthEvidence.disposition, "healthy");
    assert.equal(healthEvidence.protocolVersion, "2025-11-25");
    assert.equal(typeof healthEvidence.responseTimeMs, "number");
    assert.match(JSON.stringify(record(health.structuredContent).contentTrust), /untrusted-target-derived/);

    const beforeDefault = await readFile(audit, "utf8");
    const defaultResponse = await client.callTool({
      name: "validate", arguments: { server, protocolEra: "legacy", mcpspec: "2025-11-25" },
    }, undefined, { timeout: 60_000, signal: operationSignal });
    assert.equal(defaultResponse.isError, true);
    assert.equal(record(defaultResponse.structuredContent).exitCode, 64);
    assert.equal(await readFile(audit, "utf8"), beforeDefault);

    const response = await client.callTool({
      name: "validate", arguments: { server, protocolEra: "legacy", mcpspec: "2025-11-25", assurance: "inventory" },
    }, undefined, { timeout: 90_000, signal: operationSignal });
    const envelope = record(response.structuredContent);
    assert.equal(envelope.command, "validate");
    assert.equal(envelope.exitCode, 0, JSON.stringify(envelope.error));
    assert.equal(response.isError, false);
    if (artifactRoot) {
      assert.ok(Array.isArray(envelope.artifacts) && envelope.artifacts.length > 0);
      const htmlArtifact = record(envelope.artifacts.find(value => record(value).mimeType === "text/html"));
      assert.equal(typeof htmlArtifact.uri, "string");
      const beforeRead = await readFile(audit, "utf8");
      const retained = await client.readResource({ uri: String(htmlArtifact.uri) });
      const content = record(retained.contents[0]);
      assert.equal(typeof content.blob, "string");
      const bytes = Buffer.from(String(content.blob), "base64");
      assert.equal(createHash("sha256").update(bytes).digest("hex"), htmlArtifact.sha256);
      assert.equal(bytes.length, htmlArtifact.sizeBytes);
      assert.match(bytes.toString("utf8"), /MCPVal/);
      assert.equal(await readFile(audit, "utf8"), beforeRead, "Reading retained reports must not contact the target.");
      assert.ok(!JSON.stringify(envelope.artifacts).includes(artifactRoot), "Opaque references must not expose filesystem paths.");
    } else {
      assert.equal(envelope.artifacts, undefined);
      await assert.rejects(client.readResource({ uri: "mcpval://artifacts/not-an-id" }), /storage is disabled/);
    }
    assert.match(JSON.stringify(envelope.contentTrust), /untrusted-target-derived/);
    const result = record(envelope.result);
    assert.equal(result.documentType, "mcpval.assurance-result");
    assert.equal(result.documentSchemaVersion, "3.9.0");
    assert.match(String(record(result.run).assessmentScopeSha256), /^[a-f0-9]{64}$/);
    const policy = record(result.policyDecision);
    assert.equal(typeof policy.passed, "boolean");
    assert.ok(Array.isArray(response.content));
    const text = response.content.map(record).filter(item => item.type === "text").map(item => String(item.text)).join("\n");
    assert.ok(text.includes(`Policy Disposition: ${policy.passed ? "passed" : "failed"}`),
      "Text must use the actual serialized policyDecision, not an invented model-property name.");
    const evidence = record(record(result.assurance).evidenceSummary);
    assert.ok(text.includes(`Baseline Declarations: ${evidence.covered}/${evidence.applicableDeclarations} applicable covered; ${evidence.totalDeclarations} total`));
    assert.equal(record(result.run).executionMode, "safe");
    assert.equal(record(result.serverConfig).protocolEra, "legacy");
    const tools = record(record(result.measurements).toolValidation);
    assert.equal(tools.toolsDiscovered, 2);
    assert.ok(Array.isArray(tools.toolResults) && tools.toolResults.length > 0);
    assert.ok(tools.toolResults.every(tool => record(tool).executionSuccessful === false));
    const assurance = record(result.assurance);
    assert.equal(record(assurance.profile).profileId, "inventory");
    assert.ok(Array.isArray(assurance.claims) && assurance.claims.length > 0);
    assert.ok(!JSON.stringify(result).includes("MCPVAL_TOKEN"));
    const observed = await assertSafeMethodAudit(audit);
    assert.ok(!(await readdir(root)).some(name => name.startsWith("mcpval-mcp-")), "Wrapper temporary artifacts must be removed after returning canonical data.");
    const cancel = new AbortController();
    const pending = client.callTool({ name: "validate", arguments: {
      server: `${server} --hold-method tools/list`, protocolEra: "legacy", mcpspec: "2025-11-25", assurance: "inventory",
    } }, undefined, { timeout: 60_000, signal: AbortSignal.any([operationSignal, cancel.signal]) })
      .then(reply => ({ rejected: false as const, reply }), () => ({ rejected: true as const }));
    await waitFor(async () => {
      const methods = (await readFile(audit, "utf8")).trim().split("\n").slice(observed.length);
      return methods.some(line => record(JSON.parse(line)).method === "tools/list");
    }, AbortSignal.any([AbortSignal.timeout(10_000), operationSignal]));
    const wrapperPid = transport.pid;
    if (termination === "request-cancellation") cancel.abort();
    else if (process.platform === "win32") await transport.close();
    else {
      assert.ok(wrapperPid);
      process.kill(wrapperPid, "SIGTERM");
    }
    const outcome = await pending;
    if (termination === "request-cancellation") assert.equal(outcome.rejected, true);
    else if (!outcome.rejected) {
      assert.equal(outcome.reply.isError, true);
      assert.equal(record(outcome.reply.structuredContent).exitCode, 124);
    }
    await waitForOwnedExit();
    if (termination === "host-shutdown" && wrapperPid) await waitFor(async () => !isAlive(wrapperPid));
    await waitFor(async () => !(await readdir(root)).some(name => name.startsWith("mcpval-mcp-")));
  } finally {
    lifecycle.abort();
    ownedWrapperPid ??= transport.pid;
    const cleanupErrors: unknown[] = [];
    try { await client.close(); } catch (error) { cleanupErrors.push(error); }
    try { await transport.close(); } catch (error) { cleanupErrors.push(error); }
    if (ownedWrapperPid) await waitFor(async () => !isAlive(ownedWrapperPid));
    if (targetCommandIssued) await waitForOwnedExit();
    await rm(root, { recursive: true, force: true });
    if (artifactRoot) await rm(artifactRoot, { recursive: true, force: true });
    if (cleanupErrors.length) throw new AggregateError(cleanupErrors, "Integration transport cleanup failed.");
  }
});
}