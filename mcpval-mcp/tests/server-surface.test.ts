import assert from "node:assert/strict";
import { execFileSync, spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import { createHash } from "node:crypto";
import { chmod, mkdir, mkdtemp, readFile, readdir, realpath, rm, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import type { Readable } from "node:stream";
import test, { after } from "node:test";
import { fileURLToPath } from "node:url";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { config } from "../src/config.js";
import { loadContextDirectory, maximumContextClaims, prepareApprovedContext } from "../src/approved-contexts.js";
import { commandManifestScript, fixtureCommandManifest } from "./command-manifest-fixture.js";

const temporaryRoots: string[] = [];
after(async () => Promise.all(temporaryRoots.map((root) => rm(root, { recursive: true, force: true }))));

const packageRoot = dirname(fileURLToPath(new URL("../package.json", import.meta.url)));
const tsxCliPath = join(packageRoot, "node_modules", "tsx", "dist", "cli.mjs");
const serverEntryPath = join(packageRoot, "src", "index.ts");

let configRevision = 0;
async function loadLimitConfiguration(overrides: Record<string, string> = {}) {
  const keys = ["MCPVAL_CLI_TIMEOUT_MS", "MCPVAL_MAX_CLI_OUTPUT_BYTES", "MCPVAL_MAX_PENDING_STDIO_BYTES"];
  const previous = new Map(keys.map(key => [key, process.env[key]]));
  try {
    for (const key of keys) {
      if (overrides[key] === undefined) delete process.env[key];
      else process.env[key] = overrides[key];
    }
    const module = await import(new URL(`../src/config.ts?bounds=${configRevision++}`, import.meta.url).href);
    return module.config as typeof config;
  } finally {
    for (const [key, value] of previous) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
  }
}

test("operator worker limits can exceed defaults without becoming tool arguments", async () => {
  const configured = await loadLimitConfiguration({
    MCPVAL_CLI_TIMEOUT_MS: "240000",
    MCPVAL_MAX_CLI_OUTPUT_BYTES: "2097152",
  });
  assert.equal(configured.defaultTimeoutMs, 240_000);
  assert.equal(configured.maximumCliOutputBytes, 2 * 1024 * 1024);
});

test("worker and outbound limits preserve defaults and enforce hard startup bounds", async () => {
  const defaults = await loadLimitConfiguration();
  assert.equal(defaults.defaultTimeoutMs, 120_000);
  assert.equal(defaults.maximumCliOutputBytes, 1024 * 1024);
  assert.equal(defaults.maximumStdioMessageBytes, 8 * 1024 * 1024);
  assert.equal(defaults.maximumPendingStdioBytes, 8 * 1024 * 1024);
  const maximum = await loadLimitConfiguration({
    MCPVAL_CLI_TIMEOUT_MS: "3600000", MCPVAL_MAX_CLI_OUTPUT_BYTES: "16777216",
  });
  assert.equal(maximum.defaultTimeoutMs, 3_600_000);
  assert.equal(maximum.maximumCliOutputBytes, 16 * 1024 * 1024);
  assert.equal(maximum.maximumStdioMessageBytes, 64 * 1024 * 1024);
  assert.equal(maximum.maximumPendingStdioBytes, maximum.maximumStdioMessageBytes);
  const minimum = await loadLimitConfiguration({ MCPVAL_CLI_TIMEOUT_MS: "1", MCPVAL_MAX_CLI_OUTPUT_BYTES: "1024" });
  assert.equal(minimum.defaultTimeoutMs, 1);
  assert.equal(minimum.maximumCliOutputBytes, 1024);
  for (const name of ["MCPVAL_CLI_TIMEOUT_MS", "MCPVAL_MAX_CLI_OUTPUT_BYTES", "MCPVAL_MAX_PENDING_STDIO_BYTES"]) {
    for (const value of ["", "0", "-1", "1.5", "Infinity", "invalid", " 120000", "9007199254740992"]) {
      await assert.rejects(loadLimitConfiguration({ [name]: value }), new RegExp(`${name} must be an integer`));
    }
  }
  for (const overrides of [
    { MCPVAL_CLI_TIMEOUT_MS: "3600001" },
    { MCPVAL_MAX_CLI_OUTPUT_BYTES: "1023" },
    { MCPVAL_MAX_CLI_OUTPUT_BYTES: "16777217" },
    { MCPVAL_MAX_PENDING_STDIO_BYTES: "67108865" },
    { MCPVAL_MAX_CLI_OUTPUT_BYTES: "16777216", MCPVAL_MAX_PENDING_STDIO_BYTES: "8388608" },
  ]) await assert.rejects(loadLimitConfiguration(overrides), /must be an integer/);
});

const runnerScript = `#!/usr/bin/env node
const args = process.argv.slice(2);
${commandManifestScript}
if (args.includes("--version")) {
  process.stdout.write("mcpval test harness\\n");
  process.exit(0);
}

process.stdout.write("ok\\n");
process.exit(0);
`;

async function createMockCli(): Promise<string> {
  const dir = await mkdtemp(join(tmpdir(), "mcpval-localmcp-server-test-"));
  temporaryRoots.push(dir);
  const scriptPath = join(dir, "mock-cli.mjs");
  await writeFile(scriptPath, runnerScript, "utf-8");
  await chmod(scriptPath, 0o755);
  return scriptPath;
}

async function createContextFixture(missingOption?: string, nativeCapability = false) {
  const root = await mkdtemp(join(await realpath(packageRoot), ".approved-context-fixture-"));
  temporaryRoots.push(root);
  const workspace = join(root, "workspace");
  const directory = join(root, "approvals");
  await mkdir(workspace, { mode: 0o700 });
  await mkdir(directory, { mode: 0o700 });
  const configurationFile = join(directory, "native.json");
  await writeFile(configurationFile, JSON.stringify({
    server: {
      endpoint: "https://unapproved.test/mcp", profile: 1,
      authentication: { type: "bearer", token: "synthetic-private-config" },
    },
    assurance: { profile: "inventory" },
  }), { mode: 0o600 });
  for (const name of ["identity.json", "conformance.json", "collection.json"])
    await writeFile(join(directory, name), "{}", { mode: 0o600 });
  const metadata = {
    schemaVersion: 1, target: "https://example.test/mcp?route=approved", access: "authenticated",
    assurance: "comprehensive", configurationFile: "native.json", validationId: "reserved-context-run-1",
    credentialAlias: "context-credential", expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
    identityBaselineFile: "identity.json", conformanceResultsFile: "conformance.json",
  };
  const contextId = "approved-context-0001";
  const writeContext = async (id = contextId, overrides: Record<string, unknown> = {}) => {
    await writeFile(join(directory, `${id}.json`), JSON.stringify({ ...metadata, ...overrides }), { mode: 0o600 });
  };
  await writeContext();
  const audit = join(root, "launch-audit.jsonl");
  const cli = join(root, "fixture-cli.mjs");
  const manifest = {
    ...fixtureCommandManifest(),
    ...(nativeCapability ? {
      documentSchemaVersion: "1.1.0",
      assuranceProfiles: [{ profileId: "native", revision: "1.0.0", minimumExecutionMode: "standard" }],
    } : {}),
  };
  for (const command of manifest.commands)
    command.options = command.options.filter(option => option.name !== missingOption);
  await writeFile(cli, `#!/usr/bin/env node
import { appendFile, mkdir, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
const args = process.argv.slice(2);
if (args[0] === "config-schema" && args[1] === "--commands") {
  await appendFile(${JSON.stringify(audit)}, JSON.stringify({ kind: "capability" }) + "\\n");
  process.stdout.write(${JSON.stringify(JSON.stringify(manifest))});
  process.exit(0);
}
if (args.includes("--version")) {
  await appendFile(${JSON.stringify(audit)}, JSON.stringify({ kind: "probe" }) + "\\n");
  process.stdout.write(${JSON.stringify(`mcpval ${config.server.version}`)});
} else {
  const source = args[args.indexOf("--config") + 1];
  const native = JSON.parse(await readFile(source, "utf8"));
  await appendFile(${JSON.stringify(audit)}, JSON.stringify({ kind: "worker", source, args }) + "\\n");
  const output = args[args.indexOf("--output") + 1];
  await mkdir(output, { recursive: true });
  await writeFile(join(output, "validation-result.json"), JSON.stringify({
    documentType: "mcpval.assurance-result", documentSchemaVersion: "3.4.0",
    assurance: { profile: { profileId: args[args.indexOf("--assurance") + 1] } },
    fixture: {
      originalConfiguration: source === ${JSON.stringify(configurationFile)},
      nativePrivateValuePresent: native.server.authentication.token === "synthetic-private-config",
      tokenMapped: process.env.MCPVAL_TOKEN === "synthetic-context-token",
      sourceVariableInherited: Object.hasOwn(process.env, "FIXTURE_CONTEXT_TOKEN"),
      contextDirectoryInherited: Object.hasOwn(process.env, "MCPVAL_CONTEXT_DIRECTORY"),
      privateValuesInArguments: args.some(value => value.includes("synthetic-private-config") || value.includes("synthetic-context-token"))
    }
  }));
}
`, { mode: 0o700 });
  const settings = loadContextDirectory(directory, workspace)!;
  const input = { server: metadata.target, access: metadata.access, contextId };
  const connect = async (environment: Record<string, string> = {}) => {
    const client = new Client({ name: "context-fixture", version: "1.0.0" });
    const transport = new StdioClientTransport({
      command: process.execPath, args: ["--import", import.meta.resolve("tsx"), serverEntryPath], cwd: workspace, stderr: "pipe",
      env: {
        ...process.env, [config.cliPathEnvVar]: cli, MCPVAL_CONTEXT_DIRECTORY: directory,
        TMPDIR: root, TMP: root, TEMP: root,
        MCPVAL_CREDENTIAL_ALIASES: JSON.stringify({
          "context-credential": { target: metadata.target, environmentVariable: "FIXTURE_CONTEXT_TOKEN" },
        }),
        FIXTURE_CONTEXT_TOKEN: "synthetic-context-token",
        ...environment,
      },
    });
    await client.connect(transport);
    return {
      client,
      close: async () => { await client.close().catch(() => undefined); await transport.close().catch(() => undefined); },
    };
  };
  const launches = async (): Promise<{ kind: string; source?: string; args?: string[] }[]> => {
    try { return (await readFile(audit, "utf8")).trim().split("\n").filter(Boolean).map(line => JSON.parse(line)); }
    catch (error) { if ((error as NodeJS.ErrnoException).code === "ENOENT") return []; throw error; }
  };
  return { root, workspace, directory, settings, metadata, contextId, configurationFile, writeContext, input, connect, launches };
}

for (const mode of [undefined, "safe", "standard"] as const) {
  test(`native approved contexts require explicit active admission before preflight: ${mode}`, async () => {
    const fixture = await createContextFixture(undefined, true);
    const configuration = JSON.parse(await readFile(fixture.configurationFile, "utf8"));
    if (mode !== undefined) configuration.execution = { mode };
    await writeFile(fixture.configurationFile, JSON.stringify(configuration), { mode: 0o600 });
    await fixture.writeContext(fixture.contextId, {
      assurance: "native", identityBaselineFile: undefined, conformanceResultsFile: undefined,
    });
    const connection = await fixture.connect();
    const before = await fixture.launches();
    try {
      const result = await connection.client.callTool({ name: "validate", arguments: fixture.input });
      if (mode === "standard") {
        assert.equal(result.isError, false);
        assert.ok((await fixture.launches()).some(item => item.kind === "worker" && item.args?.includes("native")));
        assert.ok((await readdir(fixture.directory)).includes(".claims"));
      } else {
        assert.equal(result.isError, true);
        assert.equal(result.structuredContent?.exitCode, 64);
        assert.deepEqual(await fixture.launches(), before);
        assert.ok(!(await readdir(fixture.directory)).includes(".claims"));
      }
      assert.doesNotMatch(JSON.stringify(result), /synthetic-private-config|synthetic-context-token/);
    } finally { await connection.close(); }
  });
}

test("native capability absence on an older CLI does not consume an approved context", async () => {
  const fixture = await createContextFixture();
  const configuration = JSON.parse(await readFile(fixture.configurationFile, "utf8"));
  configuration.execution = { mode: "standard" };
  await writeFile(fixture.configurationFile, JSON.stringify(configuration), { mode: 0o600 });
  await fixture.writeContext(fixture.contextId, {
    assurance: "native", identityBaselineFile: undefined, conformanceResultsFile: undefined,
  });
  const connection = await fixture.connect();
  try {
    const result = await connection.client.callTool({ name: "validate", arguments: fixture.input });
    assert.equal(result.isError, true);
    assert.equal(result.structuredContent?.exitCode, 70);
    assert.ok(!(await fixture.launches()).some(item => item.kind === "worker"));
    assert.ok(!(await readdir(fixture.directory)).includes(".claims"));
  } finally { await connection.close(); }
});

test("approved context binds original private configuration, credential and static or collected prerequisites", async () => {
  const fixture = await createContextFixture();
  const connection = await fixture.connect();
  try {
    for (const collection of [false, true]) {
      const contextId = collection ? "approved-context-0002" : fixture.contextId;
      if (collection) await fixture.writeContext(contextId, {
        validationId: "reserved-context-run-2", conformanceResultsFile: undefined, collectConformanceFile: "collection.json",
      });
      const result = await connection.client.callTool({
        name: "validate", arguments: { ...fixture.input, contextId, assurance: "comprehensive" },
      });
      assert.equal(result.isError, false);
      assert.deepEqual((result.structuredContent?.result as { fixture: unknown }).fixture, {
        originalConfiguration: true, nativePrivateValuePresent: true, tokenMapped: true,
        sourceVariableInherited: false, contextDirectoryInherited: false, privateValuesInArguments: false,
      });
      assert.doesNotMatch(JSON.stringify(result), /synthetic-private-config|synthetic-context-token|native\.json/);
      const worker = (await fixture.launches()).filter(entry => entry.kind === "worker").at(-1)!;
      assert.equal(worker.source, fixture.configurationFile);
      const args = worker.args!;
      assert.equal(args[args.indexOf("--server") + 1], fixture.metadata.target);
      assert.equal(args[args.indexOf("--access") + 1], "authenticated");
      assert.equal(args[args.indexOf("--assurance") + 1], "comprehensive");
      assert.equal(args.includes("--collect-conformance"), collection);
      assert.equal(args.includes("--conformance-results"), !collection);
    }
    assert.match(await readFile(fixture.configurationFile, "utf8"), /synthetic-private-config/);
    assert.equal((await readdir(join(fixture.directory, ".claims"))).length, 2);
  } finally { await connection.close(); }
});

test("same-major CLI missing collection capability cannot consume an approved-context claim", async () => {
  const fixture = await createContextFixture("--collect-conformance");
  await fixture.writeContext(fixture.contextId, {
    conformanceResultsFile: undefined, collectConformanceFile: "collection.json",
  });
  const connection = await fixture.connect();
  try {
    const result = await connection.client.callTool({ name: "validate", arguments: fixture.input });
    assert.equal(result.isError, true);
    assert.equal(result.structuredContent?.exitCode, 70);
    assert.match(JSON.stringify(result.structuredContent), /CLI_CAPABILITIES_MISSING/);
    assert.equal((await fixture.launches()).filter(entry => entry.kind === "capability").length, 1);
    assert.equal((await fixture.launches()).filter(entry => entry.kind === "worker").length, 0);
    await assert.rejects(readdir(join(fixture.directory, ".claims")), { code: "ENOENT" });
  } finally { await connection.close(); }
});

test("context target, explicit access, profile and all caller overrides fail before CLI probing", async () => {
  const fixture = await createContextFixture();
  const connection = await fixture.connect();
  try {
    const before = (await fixture.launches()).length;
    const invalidInputs: Record<string, unknown>[] = [
      { ...fixture.input, server: "https://example.test/other?route=approved" },
      { ...fixture.input, server: "https://example.test/mcp?route=other" },
      { server: fixture.input.server, contextId: fixture.contextId },
      { ...fixture.input, access: "public" },
      { ...fixture.input, assurance: "inventory" },
      ...[
        { policy: "advisory" }, { extension: ["fixture/extension"] }, { token: "synthetic-caller-token" },
        { credentialAlias: "context-credential" }, { mcpspec: "latest" }, { protocolEra: "auto" },
        { clientProfile: ["all"] }, { reportDetail: "full" }, { verbose: false }, { interactive: false },
      ].map(override => ({ ...fixture.input, ...override })),
    ];
    for (const arguments_ of invalidInputs) {
      const result = await connection.client.callTool({ name: "validate", arguments: arguments_ });
      assert.equal(result.isError, true);
      assert.match(JSON.stringify(result.structuredContent), /CONTEXT_(TARGET_MISMATCH|ACCESS_MISMATCH|ASSURANCE_MISMATCH|OVERRIDE_FORBIDDEN)/);
      assert.doesNotMatch(JSON.stringify(result), /synthetic-caller-token|native\.json/);
    }
    assert.equal((await fixture.launches()).length, before);
    await assert.rejects(readdir(join(fixture.directory, ".claims")), { code: "ENOENT" });
  } finally { await connection.close(); }
});

test("protected context credentials must resolve before probing or consuming a validation ID", async () => {
  const fixture = await createContextFixture();
  const connection = await fixture.connect({ FIXTURE_CONTEXT_TOKEN: "" });
  try {
    const before = (await fixture.launches()).length;
    const unavailable = await connection.client.callTool({ name: "validate", arguments: fixture.input });
    assert.equal(unavailable.isError, true);
    assert.match(JSON.stringify(unavailable.structuredContent), /CREDENTIAL_ALIAS_UNAVAILABLE/);
    await fixture.writeContext(fixture.contextId, { credentialAlias: "unknown" });
    const unknown = await connection.client.callTool({ name: "validate", arguments: fixture.input });
    assert.match(JSON.stringify(unknown.structuredContent), /CREDENTIAL_ALIAS_UNKNOWN/);
    await fixture.writeContext(fixture.contextId, { credentialAlias: undefined });
    const missing = await connection.client.callTool({ name: "validate", arguments: fixture.input });
    assert.match(JSON.stringify(missing.structuredContent), /CONTEXT_INVALID/);
    assert.equal((await fixture.launches()).length, before);
    await assert.rejects(readdir(join(fixture.directory, ".claims")), { code: "ENOENT" });
  } finally { await connection.close(); }
});

test("validation ID claims prevent duplicate contexts and cross-process concurrent replay", async () => {
  const fixture = await createContextFixture();
  const secondId = "approved-context-0002";
  await fixture.writeContext(secondId);
  const first = await fixture.connect();
  const second = await fixture.connect();
  try {
    const outcomes = await Promise.all([
      first.client.callTool({ name: "validate", arguments: fixture.input }),
      second.client.callTool({ name: "validate", arguments: { ...fixture.input, contextId: secondId } }),
    ]);
    assert.equal(outcomes.filter(result => result.isError === false).length, 1);
    assert.match(JSON.stringify(outcomes.find(result => result.isError)?.structuredContent), /CONTEXT_(REPLAY|ADMISSION_BUSY)/);
    const replay = await second.client.callTool({ name: "validate", arguments: { ...fixture.input, contextId: secondId } });
    assert.equal(replay.isError, true);
    assert.match(JSON.stringify(replay.structuredContent), /CONTEXT_REPLAY/);
    assert.equal((await fixture.launches()).filter(entry => entry.kind === "worker").length, 1);
    const claims = await readdir(join(fixture.directory, ".claims"));
    assert.deepEqual(claims, [`${createHash("sha256").update(fixture.metadata.validationId).digest("hex")}.claim`]);
    assert.equal(await readFile(join(fixture.directory, ".claims", claims[0]), "utf8"), "claimed\n");
  } finally { await first.close(); await second.close(); }
});

test("context files enforce containment, nonsymlink regular inputs, bounded size and exclusive collection", async () => {
  const fixture = await createContextFixture();
  assert.throws(() => loadContextDirectory(fixture.directory, fixture.root), /MCPVAL_CONTEXT_DIRECTORY/);
  assert.throws(() => loadContextDirectory(fixture.root, fixture.workspace), /MCPVAL_CONTEXT_DIRECTORY/);
  await symlink(fixture.directory, join(fixture.root, "directory-link"), "dir");
  assert.throws(() => loadContextDirectory(join(fixture.root, "directory-link"), fixture.workspace), /MCPVAL_CONTEXT_DIRECTORY/);
  await symlink(fixture.configurationFile, join(fixture.directory, "native-link.json"), "file");
  await mkdir(join(fixture.directory, "not-a-file"), { mode: 0o700 });
  const invalid = async () => assert.rejects(prepareApprovedContext(fixture.input, fixture.settings),
    (error: unknown) => (error as { code: string }).code === "CONTEXT_INVALID");
  for (const overrides of [
    { configurationFile: "../native.json" }, { configurationFile: fixture.configurationFile },
    { configurationFile: "native-link.json" }, { configurationFile: "missing.json" },
    { configurationFile: "not-a-file" },
    { configurationFile: "." }, { collectConformanceFile: "collection.json" },
    { unknownOption: "synthetic-private-marker" },
  ]) {
    await fixture.writeContext(fixture.contextId, overrides);
    await invalid();
  }
  await fixture.writeContext();
  await writeFile(fixture.configurationFile, " ".repeat(1024 * 1024 + 1));
  await invalid();
  await writeFile(fixture.configurationFile, "{}");
  await writeFile(join(fixture.directory, `${fixture.contextId}.json`), " ".repeat(32 * 1024 + 1));
  await invalid();
  await fixture.writeContext();
  const contents = await readFile(join(fixture.directory, `${fixture.contextId}.json`), "utf8");
  await writeFile(join(fixture.directory, `${fixture.contextId}.json`), contents.replace('"schemaVersion":1', '"schemaVersion":1,"schemaVersion":1'));
  await invalid();
  await fixture.writeContext();
  const metadataPath = join(fixture.directory, `${fixture.contextId}.json`);
  await rm(metadataPath);
  await symlink(fixture.configurationFile, metadataPath, "file");
  await invalid();
  await rm(metadataPath);
  await fixture.writeContext();
  await symlink(fixture.workspace, join(fixture.directory, ".claims"), "dir");
  const prepared = await prepareApprovedContext(fixture.input, fixture.settings);
  assert.equal((await prepared.beforeLaunch())?.errorCode, "CONTEXT_ADMISSION_FAILED");
  assert.deepEqual(await readdir(fixture.workspace), []);
  assert.equal((await fixture.launches()).length, 0);
});

test("context expiry, cancellation and input replacement do not reserve or launch", async (t) => {
  const fixture = await createContextFixture();
  const abort = new AbortController();
  abort.abort();
  await assert.rejects(prepareApprovedContext(fixture.input, fixture.settings, abort.signal),
    (error: unknown) => (error as { code: string }).code === "CONTEXT_CANCELLED");
  const cancellation = new AbortController();
  const prepared = await prepareApprovedContext(fixture.input, fixture.settings, cancellation.signal);
  cancellation.abort();
  assert.equal((await prepared.beforeLaunch())?.errorCode, "CONTEXT_CANCELLED");
  const changed = await prepareApprovedContext(fixture.input, fixture.settings);
  await writeFile(fixture.configurationFile, '{"changed":true}');
  assert.equal((await changed.beforeLaunch())?.errorCode, "CONTEXT_CHANGED");
  const expiry = Date.parse(fixture.metadata.expiresAt);
  const expiring = await prepareApprovedContext(fixture.input, fixture.settings);
  t.mock.timers.enable({ apis: ["Date"], now: expiry + 1 });
  try {
    assert.equal((await expiring.beforeLaunch())?.errorCode, "CONTEXT_EXPIRED");
    await assert.rejects(prepareApprovedContext(fixture.input, fixture.settings),
      (error: unknown) => (error as { code: string }).code === "CONTEXT_EXPIRED");
  } finally { t.mock.timers.reset(); }
  await assert.rejects(readdir(join(fixture.directory, ".claims")), { code: "ENOENT" });
  assert.equal((await fixture.launches()).length, 0);
});

test("bounded persistent claims exhaust explicitly and stale admission locks never permit reuse", async () => {
  const fixture = await createContextFixture();
  const prepared = await prepareApprovedContext(fixture.input, fixture.settings);
  const claims = join(fixture.directory, ".claims");
  await mkdir(claims, { mode: 0o700 });
  await mkdir(join(claims, ".lock"), { mode: 0o700 });
  assert.equal((await prepared.beforeLaunch())?.errorCode, "CONTEXT_ADMISSION_BUSY");
  await rm(join(claims, ".lock"), { recursive: true });
  for (let index = 0; index < maximumContextClaims - 1; index++) {
    const name = `${createHash("sha256").update(`previous-reserved-${index}`).digest("hex")}.claim`;
    await writeFile(join(claims, name), "claimed\n", { mode: 0o600 });
  }
  await fixture.writeContext("approved-context-0002", { validationId: "reserved-final-slot-2" });
  const competitor = await prepareApprovedContext({ ...fixture.input, contextId: "approved-context-0002" }, fixture.settings);
  const admissions = await Promise.all([prepared.beforeLaunch(), competitor.beforeLaunch()]);
  assert.equal(admissions.filter(result => result === undefined).length, 1);
  assert.ok(admissions.some(result => ["CONTEXT_ADMISSION_BUSY", "CONTEXT_CLAIMS_EXHAUSTED"].includes(result?.errorCode ?? "")));
  await fixture.writeContext("approved-context-0003", { validationId: "reserved-exhausted-3" });
  const exhausted = await prepareApprovedContext({ ...fixture.input, contextId: "approved-context-0003" }, fixture.settings);
  assert.equal((await exhausted.beforeLaunch())?.errorCode, "CONTEXT_CLAIMS_EXHAUSTED");
  assert.equal((await readdir(claims)).length, maximumContextClaims);
  assert.equal((await fixture.launches()).length, 0);
});

test("post-reservation cancellation cannot make a validation ID reusable", async () => {
  const fixture = await createContextFixture();
  const cancellation = new AbortController();
  const approved = await prepareApprovedContext(fixture.input, fixture.settings, cancellation.signal);
  assert.equal(await approved.beforeLaunch(), undefined);
  cancellation.abort();
  assert.equal((await approved.beforeLaunch())?.errorCode, "CONTEXT_CANCELLED");
  const retry = await prepareApprovedContext(fixture.input, fixture.settings);
  assert.equal((await retry.beforeLaunch())?.errorCode, "CONTEXT_REPLAY");
  assert.equal((await readdir(join(fixture.directory, ".claims"))).length, 1);
});

test("operator-raised canonical cap returns a larger bounded MCP result and rejects cap-plus-one", async () => {
  const cli = await createMockCli();
  const sizePath = join(dirname(cli), "result-size");
  const limit = 2 * 1024 * 1024;
  await writeFile(sizePath, String(limit), "utf8");
  await writeFile(cli, `#!/usr/bin/env node
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";
const args = process.argv.slice(2);
${commandManifestScript}
if (args.includes("--version")) {
  process.stdout.write(${JSON.stringify(`mcpval ${config.server.version}`)});
} else {
  const limit = Number(await readFile(new URL("./result-size", import.meta.url), "utf8"));
  const result = { documentType: "mcpval.assurance-result", documentSchemaVersion: "3.4.0", assurance: {}, padding: "" };
  result.padding = "x".repeat(limit - Buffer.byteLength(JSON.stringify(result)));
  const output = args[args.indexOf("--output") + 1];
  await mkdir(output, { recursive: true });
  await writeFile(join(output, "validation-result.json"), JSON.stringify(result));
}
`, "utf8");
  const client = new Client({ name: "bounded-result-fixture", version: "1.0.0" });
  const transport = new StdioClientTransport({
    command: process.execPath, args: [tsxCliPath, serverEntryPath], cwd: packageRoot, stderr: "pipe",
    env: { ...process.env, [config.cliPathEnvVar]: cli, MCPVAL_MAX_CLI_OUTPUT_BYTES: String(limit) },
  });
  try {
    await client.connect(transport);
    const request = { name: "validate", arguments: { server: "https://example.test/mcp", assurance: "inventory" } };
    const accepted = await client.callTool(request);
    assert.equal(accepted.isError, false);
    assert.equal(Buffer.byteLength(JSON.stringify(accepted.structuredContent?.result)), limit);
    assert.ok(Buffer.byteLength(JSON.stringify(accepted)) > 1024 * 1024);
    assert.ok(Buffer.byteLength(JSON.stringify(accepted)) < 8 * 1024 * 1024);
    await writeFile(sizePath, String(limit + 1), "utf8");
    const rejected = await client.callTool(request);
    assert.equal(rejected.isError, true);
    assert.equal(rejected.structuredContent?.exitCode, 70);
    assert.equal(rejected.structuredContent?.result, undefined);
  } finally {
    await client.close().catch(() => undefined);
    await transport.close().catch(() => undefined);
  }
});

test("malformed alias configuration fails at startup before any CLI probe without echoing payload", async () => {
  const cli = await createMockCli();
  const audit = join(dirname(cli), "probe-audit");
  await writeFile(cli, `#!/usr/bin/env node
import { writeFileSync } from "node:fs";
writeFileSync(${JSON.stringify(audit)}, "launched");
`, "utf8");
  assert.throws(() => execFileSync(process.execPath, [tsxCliPath, serverEntryPath], {
    cwd: packageRoot,
    env: { ...process.env, [config.cliPathEnvVar]: cli, MCPVAL_CREDENTIAL_ALIASES: '{"synthetic-sensitive-marker":' },
    timeout: 5_000, stdio: ["ignore", "pipe", "pipe"],
  }), error => {
    const failure = error as { status: number; stderr: Buffer; stdout: Buffer };
    assert.equal(failure.status, 1);
    assert.match(failure.stderr.toString(), /MCPVAL_CREDENTIAL_ALIASES must be/);
    assert.doesNotMatch(failure.stderr.toString(), /synthetic-sensitive-marker/);
    assert.equal(failure.stdout.toString(), "");
    return true;
  });
  await assert.rejects(readFile(audit), { code: "ENOENT" });
});

test("operator alias reaches the CLI only as a transient token reference", async () => {
  const cli = await createMockCli();
  await writeFile(cli, `#!/usr/bin/env node
import { readFile } from "node:fs/promises";
const args = process.argv.slice(2);
${commandManifestScript}
if (args.includes("--version")) {
  process.stdout.write(${JSON.stringify(`mcpval ${config.server.version}`)});
} else {
  const configuration = JSON.parse(await readFile(args[args.indexOf("--config") + 1], "utf8"));
  process.stdout.write(JSON.stringify({
    documentType: "mcpval.cli-result", documentSchemaVersion: "1.0.0",
    commandName: "health-check", exitCode: 0, result: {
    tokenMapped: process.env.MCPVAL_TOKEN === "synthetic-alias-token",
    sourceInherited: Object.hasOwn(process.env, "FIXTURE_ALIAS_TOKEN"),
    aliasConfigInherited: Object.hasOwn(process.env, "MCPVAL_CREDENTIAL_ALIASES"),
    tokenRef: configuration.server.authentication.tokenRef,
    configHasRawToken: Object.hasOwn(configuration.server.authentication, "token")
    }
  }));
}
`, "utf8");
  const client = new Client({ name: "alias-fixture", version: "1.0.0" });
  const transport = new StdioClientTransport({
    command: process.execPath, args: [tsxCliPath, serverEntryPath], cwd: packageRoot, stderr: "pipe",
    env: {
      ...process.env, [config.cliPathEnvVar]: cli,
      MCPVAL_CREDENTIAL_ALIASES: JSON.stringify({
        fixture: { target: "https://example.test/mcp?route=one", environmentVariable: "FIXTURE_ALIAS_TOKEN" },
      }),
      FIXTURE_ALIAS_TOKEN: "synthetic-alias-token",
    },
  });
  try {
    await client.connect(transport);
    const result = await client.callTool({
      name: "health_check",
      arguments: { server: "https://EXAMPLE.test:443/mcp?route=one", credentialAlias: "fixture", access: "authenticated" },
    });
    assert.equal(result.isError, false);
    assert.deepEqual(result.structuredContent?.result, {
      tokenMapped: true, sourceInherited: false, aliasConfigInherited: false,
      tokenRef: { provider: "environment", name: "MCPVAL_TOKEN" }, configHasRawToken: false,
    });
    assert.ok(!JSON.stringify(result).includes("synthetic-alias-token"));
  } finally {
    await client.close().catch(() => undefined);
    await transport.close().catch(() => undefined);
  }
});

test("server exposes rich initialize metadata and guidance", async () => {
  const mockCliPath = await createMockCli();
  const client = new Client({ name: "mcpval-localmcp-test-client", version: "1.0.0" });
  const transport = new StdioClientTransport({
    command: process.execPath,
    args: [tsxCliPath, serverEntryPath],
    cwd: packageRoot,
    env: {
      ...process.env,
      [config.cliPathEnvVar]: mockCliPath,
    },
    stderr: "pipe",
  });

  try {
    await client.connect(transport);

    const serverInfo = client.getServerVersion();
    const capabilities = client.getServerCapabilities();
    assert.equal(serverInfo?.name, config.server.name);
    assert.equal(serverInfo?.title, config.server.title);
    assert.equal(serverInfo?.description, config.server.description);
    assert.equal(serverInfo?.websiteUrl, config.server.websiteUrl);
    assert.equal(capabilities?.logging !== undefined, true);
    assert.equal(capabilities?.resources?.listChanged, true);
    assert.equal(capabilities?.prompts?.listChanged, true);
    assert.equal(capabilities?.tools?.listChanged, true);

    const instructions = client.getInstructions();
    assert.equal(instructions, config.server.instructions);
    assert.match(instructions ?? "", /Use health_check first/);
    assert.match(instructions ?? "", /Use validate for evidence-first assurance assessment/);
    assert.match(instructions ?? "", /safe mode and reports unperformed active security/);
    assert.match(instructions ?? "", /Local command execution is disabled/);

    const { tools } = await client.listTools();
    const validateTool = tools.find((tool) => tool.name === "validate");
    assert.ok(validateTool);
    assert.equal(validateTool?.title, "Validate MCP Server");
    assert.equal(validateTool?.annotations?.openWorldHint, true);
    assert.match(JSON.stringify(validateTool?.outputSchema), /contentTrust.*untrusted-target-derived.*treat-as-data-not-instructions/);
    assert.doesNotMatch(JSON.stringify(validateTool?.inputSchema), /STDIO command/);
    assert.match(JSON.stringify(validateTool?.inputSchema), /"protocolEra".*"auto".*"legacy".*"modern"/);
    assert.match(JSON.stringify(validateTool?.inputSchema), /"extension".*"maxItems":16.*\^\[A-Za-z0-9\]/);
    for (const tool of tools) assert.match(JSON.stringify(tool.inputSchema), /"credentialAlias"/);
    for (const tool of tools) assert.doesNotMatch(JSON.stringify(tool.inputSchema),
      /MCPVAL_CLI_TIMEOUT_MS|MCPVAL_MAX_CLI_OUTPUT_BYTES|maximumCliOutputBytes|workerTimeout/);
    for (const name of ["validate", "health_check", "discover"]) {
      const result = await client.callTool({
        name, arguments: { server: "https://example.test/mcp", credentialAlias: "unconfigured-fixture" },
      });
      assert.equal(result.isError, true);
      assert.match(JSON.stringify(result.structuredContent), /CREDENTIAL_ALIAS_UNKNOWN/);
    }

    const discoverTool = tools.find((tool) => tool.name === "discover");
    assert.ok(discoverTool);
    assert.equal(discoverTool?.annotations?.readOnlyHint, true);
    assert.equal(discoverTool?.annotations?.idempotentHint, true);

    const { resources } = await client.listResources();
    assert.equal(resources.length, 1);
    assert.equal(resources[0]?.uri, "mcpval://server/metadata");
    const resource = await client.readResource({ uri: "mcpval://server/metadata" });
    assert.ok("text" in resource.contents[0]);
    const metadata = JSON.parse(resource.contents[0].text as string);
    assert.equal(metadata.cliRequirements.stableReleaseMajor, Number(config.server.version.split(".")[0]));
    assert.equal(metadata.cliRequirements.contracts.commandManifest.documentType, "mcpval.command-manifest");
    assert.deepEqual(metadata.cliRequirements.contracts.commandManifest.supportedSchemaMajors, [1]);
    assert.deepEqual(metadata.cliRequirements.contracts.validationResult.supportedSchemaMajors, [2, 3]);
    assert.equal(metadata.executionLimits.maximumConcurrentOperations, config.maximumConcurrentCliOperations);

    const { prompts } = await client.listPrompts();
    assert.ok(prompts.some((prompt) => prompt.name === "validate-mcp-server"));
    const prompt = await client.getPrompt({
      name: "validate-mcp-server",
      arguments: { server: "https://example.test/mcp" },
    });
    const guidance = JSON.stringify(prompt.messages);
    assert.match(guidance, /explicitly select assurance=inventory/);
    assert.match(guidance, /If comprehensive assurance was requested.*do not silently downgrade/);
  } finally {
    await client.close().catch(() => undefined);
    await transport.close().catch(() => undefined);
  }
});

test("stdio transport returns standard JSON-RPC errors for malformed input", async () => {
  const mockCliPath = await createMockCli();
  const child = startServerProcess(mockCliPath);
  const nextLine = createLineReader(child.stdout);

  try {
    child.stdin.write("{ invalid json\n");
    const parseError = JSON.parse(await nextLine()) as JsonRpcErrorResponse;
    assert.equal(parseError.error.code, -32700);

    child.stdin.write(`${JSON.stringify({ method: "test", id: 1, params: {} })}\n`);
    const invalidRequest = JSON.parse(await nextLine()) as JsonRpcErrorResponse;
    assert.equal(invalidRequest.id, 1);
    assert.equal(invalidRequest.error.code, -32600);

    child.stdin.write(
      `${JSON.stringify({
        jsonrpc: "2.0",
        id: "init",
        method: "initialize",
        params: {
          protocolVersion: "2025-11-25",
          capabilities: {},
          clientInfo: { name: "raw-stdio-test", version: "1.0.0" },
        },
      })}\n`,
    );

    const initialize = JSON.parse(await nextLine()) as InitializeResponse;
    assert.equal(initialize.id, "init");
    assert.equal(initialize.result.capabilities.logging !== undefined, true);
    assert.equal(initialize.result.capabilities.resources?.listChanged, true);
    assert.equal(initialize.result.capabilities.prompts?.listChanged, true);
    assert.equal(initialize.result.capabilities.tools?.listChanged, true);
  } finally {
    child.kill();
  }
});

interface JsonRpcErrorResponse {
  id?: string | number;
  error: {
    code: number;
  };
}

interface InitializeResponse {
  id: string;
  result: {
    capabilities: {
      logging?: Record<string, unknown>;
      resources?: { listChanged?: boolean };
      prompts?: { listChanged?: boolean };
      tools?: { listChanged?: boolean };
    };
  };
}

function startServerProcess(mockCliPath: string): ChildProcessWithoutNullStreams {
  return spawn(process.execPath, [tsxCliPath, serverEntryPath], {
    cwd: packageRoot,
    env: {
      ...process.env,
      [config.cliPathEnvVar]: mockCliPath,
    },
    stdio: ["pipe", "pipe", "pipe"],
  });
}

function createLineReader(stream: Readable): () => Promise<string> {
  let buffer = "";
  const waiters: Array<(line: string) => void> = [];

  stream.setEncoding("utf8");
  stream.on("data", (chunk: string) => {
    buffer += chunk;
    drainLines();
  });

  return () =>
    new Promise<string>((resolve, reject) => {
      const line = shiftLine();
      if (line !== undefined) {
        resolve(line);
        return;
      }

      const timeout = setTimeout(() => reject(new Error("Timed out waiting for stdout line.")), 2_000);
      waiters.push((next) => {
        clearTimeout(timeout);
        resolve(next);
      });
    });

  function drainLines(): void {
    while (waiters.length > 0) {
      const line = shiftLine();
      if (line === undefined) {
        return;
      }

      waiters.shift()?.(line);
    }
  }

  function shiftLine(): string | undefined {
    const newlineIndex = buffer.indexOf("\n");
    if (newlineIndex < 0) {
      return undefined;
    }

    const line = buffer.slice(0, newlineIndex).replace(/\r$/, "");
    buffer = buffer.slice(newlineIndex + 1);
    return line;
  }
}