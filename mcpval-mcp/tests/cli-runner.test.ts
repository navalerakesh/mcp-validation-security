import assert from "node:assert/strict";
import { existsSync } from "node:fs";
import { chmod, mkdtemp, readFile, readdir, realpath, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import test, { after } from "node:test";
import fc from "fast-check";
import { config } from "../src/config.js";
import { getCliAvailability, normalizeCliExitCode, resolveCliPath, runCli } from "../src/cli-runner.js";
import { commandManifestScript, fixtureCommandManifest } from "./command-manifest-fixture.js";

const temporaryRoots: string[] = [];
after(async () => Promise.all(temporaryRoots.map((root) => rm(root, { recursive: true, force: true }))));

const canonicalResult = {
  documentType: "mcpval.assurance-result",
  documentSchemaVersion: "3.4.0",
  assurance: { profile: { profileId: "inventory" }, certificateEligibility: { status: "ineligible" } },
};

test("an explicit invalid CLI override fails without falling back", async () => {
  const previous = process.env[config.cliPathEnvVar];
  try {
    for (const value of ["", "/nonexistent/mcpval-configured-executable"]) {
      process.env[config.cliPathEnvVar] = value;
      assert.throws(() => resolveCliPath(), /MCPVAL_CLI_PATH/);
      const availability = await getCliAvailability();
      assert.equal(availability.exitCode, 70);
      assert.match(availability.stderr, /MCPVAL_CLI_PATH/);
    }
  } finally {
    if (previous === undefined) delete process.env[config.cliPathEnvVar];
    else process.env[config.cliPathEnvVar] = previous;
  }
});

const runnerScript = `#!/usr/bin/env node
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join } from "node:path";

const args = process.argv.slice(2);
${commandManifestScript}
const payload = { args };
const configIndex = args.indexOf("--config");
if (configIndex >= 0) {
  const configPath = args[configIndex + 1];
  payload.configPath = configPath;
  payload.configJson = JSON.parse(await readFile(configPath, "utf-8"));
}

const outputIndex = args.indexOf("--output");
if (outputIndex >= 0) {
  const outputDir = args[outputIndex + 1];
  payload.outputDir = outputDir;
  await mkdir(outputDir, { recursive: true });
  const layoutIndex = args.indexOf("--mock-layout");
  const layout = layoutIndex < 0 ? "flat" : args[layoutIndex + 1];
  const roots = layout === "bundle" ? [join(outputDir, "mcp-validation-fixture")]
    : layout === "staging" ? [join(outputDir, ".pending-fixture")]
    : layout === "multiple" ? [join(outputDir, "mcp-validation-first"), join(outputDir, "mcp-validation-second")]
    : layout === "missing" ? [] : [outputDir];
  for (const root of roots) {
    await mkdir(root, { recursive: true });
    const canonical = ${JSON.stringify(canonicalResult)};
    const serialized = JSON.stringify(layout === "empty-object" ? {}
      : layout === "unrelated" ? { ...canonical, documentType: "unrelated.document" }
      : layout === "future-major" ? { ...canonical, documentSchemaVersion: "4.0.0" }
      : layout === "legacy-2" ? { ...canonical, documentSchemaVersion: "2.3.0" }
      : layout === "invalid-version" ? { ...canonical, documentSchemaVersion: "2.01.0" }
      : layout === "legacy-v1" ? { overallStatus: "NeedsReview", complianceScore: 62 } : canonical);
    const body = layout === "malformed" ? '{"synthetic-private-marker":'
      : layout === "duplicate" ? serialized.replace('"assurance":', '"assurance":{},"assurance":') : serialized;
    const padding = layout === "oversized" ? " ".repeat(${config.maximumCliOutputBytes} + 1 - Buffer.byteLength(body))
      : layout === "exact-limit" ? " ".repeat(${config.maximumCliOutputBytes} - Buffer.byteLength(body)) : "";
    await writeFile(join(root, layout === "hidden" ? ".pending-result.json" : "validation-result.json"), body + padding);
    await writeFile(join(root, "validation-report.md"), "# mock report\\n");
  }
}

process.stdout.write(JSON.stringify(payload));
const exitCodeIndex = args.indexOf("--mock-exit-code");
const exitCode = exitCodeIndex < 0 ? 0 : Number(args[exitCodeIndex + 1]);
process.exit(exitCode);
`;

async function createMockCli(): Promise<string> {
  const dir = await mkdtemp(join(tmpdir(), "mcpval-localmcp-test-"));
  temporaryRoots.push(dir);
  const scriptPath = join(dir, "mock-cli.mjs");
  await writeFile(scriptPath, runnerScript, "utf-8");
  await chmod(scriptPath, 0o755);
  return scriptPath;
}

async function writeCapabilityCli(cli: string, manifest: string, probeExit = 0): Promise<string> {
  const audit = join(dirname(cli), "capability-audit.jsonl");
  await writeFile(cli, `#!/usr/bin/env node
import { appendFile } from "node:fs/promises";
const args = process.argv.slice(2);
await appendFile(${JSON.stringify(audit)}, JSON.stringify(args) + "\\n");
if (args[0] === "config-schema") {
  process.stdout.write(${JSON.stringify(manifest)});
  process.stderr.write("synthetic-untrusted-probe-stderr");
  process.exit(${probeExit});
}
process.stdout.write(JSON.stringify({ args }));
`, "utf8");
  return audit;
}

test("matching capabilities admit only invoked options, including internal config/output", async () => {
  const cli = await createMockCli();
  const manifest = fixtureCommandManifest();
  manifest.commands = manifest.commands.filter(command => command.name === "health-check");
  manifest.commands[0].options = manifest.commands[0].options.filter(option =>
    ["--config", "--output-format"].includes(option.name));
  const audit = await writeCapabilityCli(cli, JSON.stringify(manifest));
  const result = await runCli({
    command: "health-check", cliPath: cli, args: ["--output-format", "json"],
    configJson: { server: { endpoint: "https://example.test/mcp" } },
  });
  assert.equal(result.exitCode, 0);
  const launches = (await readFile(audit, "utf8")).trim().split("\n").map(line => JSON.parse(line));
  assert.deepEqual(launches[0], ["config-schema", "--commands"]);
  assert.equal(launches[1][0], "health-check");
});

for (const missing of ["--output-format", "--collect-conformance", "--config", "--output", "validate"]) {
  test(`missing capability ${missing} rejects before target or context reservation`, async () => {
    const cli = await createMockCli();
    const manifest = fixtureCommandManifest();
    manifest.commands = manifest.commands.filter(command => command.name !== missing);
    for (const command of manifest.commands) command.options = command.options.filter(option => option.name !== missing);
    const audit = await writeCapabilityCli(cli, JSON.stringify(manifest));
    let claims = 0;
    const result = await runCli({
      command: missing === "--output-format" ? "health-check" : "validate", cliPath: cli,
      args: missing === "--output-format" ? ["--output-format", "json"] : ["--collect-conformance", "/private/collection.json"],
      configFile: "/private/config.json", captureResultJson: true,
      beforeLaunch: async () => { claims++; return undefined; },
    });
    assert.equal(result.exitCode, 70);
    assert.equal(result.errorCode, "CLI_CAPABILITIES_MISSING");
    assert.equal(claims, 0);
    assert.deepEqual((await readFile(audit, "utf8")).trim().split("\n").map(line => JSON.parse(line)),
      [["config-schema", "--commands"]]);
    assert.equal(result.stdout, "");
    assert.doesNotMatch(result.stderr, /synthetic-untrusted|private/);
  });
}

test("malformed, duplicate and incompatible manifests fail without echo or admission", async () => {
  const cli = await createMockCli();
  const valid = JSON.stringify(fixtureCommandManifest());
  const duplicateCommand = fixtureCommandManifest();
  duplicateCommand.commands.push(duplicateCommand.commands[0]);
  const duplicateOption = fixtureCommandManifest();
  duplicateOption.commands[0].options.push(duplicateOption.commands[0].options[0]);
  const duplicateAlias = fixtureCommandManifest();
  duplicateAlias.commands[0].options[1].aliases.push("--config");
  const malformedOption = fixtureCommandManifest();
  malformedOption.commands[0].options[0].arity.maximum = -1;
  for (const raw of [
    "", "synthetic-untrusted", "null", "[]", "{}", valid.replace("mcpval.command-manifest", "unrelated"),
    valid.replace("1.0.0", "2.0.0"), valid.replace("1.0.0", "1.01.0"),
    valid.replace('"documentType":', '"documentType":"synthetic-untrusted","documentType":'),
    valid.replace('"rootOptions":', '"root\\u004fptions":[],"rootOptions":'),
    JSON.stringify(duplicateCommand), JSON.stringify(duplicateOption), JSON.stringify(duplicateAlias),
    JSON.stringify(malformedOption), valid.replace('"commands":[', '"commands":[null,'),
  ]) {
    await writeCapabilityCli(cli, raw);
    const result = await runCli({
      command: "validate", cliPath: cli,
      beforeLaunch: async () => { assert.fail("Malformed manifest must not consume approval"); },
    });
    assert.equal(result.errorCode, "CLI_CAPABILITIES_INVALID");
    assert.equal(result.exitCode, 70);
    assert.equal(result.stdout, "");
    assert.doesNotMatch(result.stderr, /synthetic-untrusted/);
  }
});

test("capability probe unavailability preserves numeric failures and never echoes output", async () => {
  const cli = await createMockCli();
  for (const exit of [64, 70, 124]) {
    await writeCapabilityCli(cli, "synthetic-untrusted-probe", exit);
    const result = await runCli({ command: "validate", cliPath: cli });
    assert.equal(result.exitCode, exit);
    assert.equal(result.stdout, "");
    assert.doesNotMatch(result.stderr, /synthetic-untrusted/);
  }
});

test("replaced executable is re-probed without cached capability credit", async () => {
  const cli = await createMockCli();
  await writeCapabilityCli(cli, JSON.stringify(fixtureCommandManifest()));
  assert.equal((await runCli({ command: "health-check", cliPath: cli, args: ["--output-format", "json"] })).exitCode, 0);
  const changed = fixtureCommandManifest();
  changed.commands[1].options = [];
  await writeCapabilityCli(cli, JSON.stringify(changed));
  const result = await runCli({ command: "health-check", cliPath: cli, args: ["--output-format", "json"] });
  assert.equal(result.errorCode, "CLI_CAPABILITIES_MISSING");
});

test("pre-abort launches neither capability probe nor approved target", async () => {
  const cli = await createMockCli();
  const audit = await writeCapabilityCli(cli, JSON.stringify(fixtureCommandManifest()));
  const result = await runCli({
    command: "validate", cliPath: cli, signal: AbortSignal.abort(),
    beforeLaunch: async () => { assert.fail("Pre-aborted request must not reserve approval"); },
  });
  assert.equal(result.exitCode, 124);
  assert.equal(existsSync(audit), false);
});

test("real CLI probes omit ambient credentials while assessment receives the explicit token", async () => {
  const cli = await createMockCli();
  await writeFile(cli, `#!/usr/bin/env node
const args = process.argv.slice(2);
if (args[0] === "config-schema" &&
    ["MCPVAL_TOKEN", "MCPVAL_ATTESTATION_PRIVATE_KEY_PEM", "AMBIENT_CREDENTIAL_CANARY"].some(key => Object.hasOwn(process.env, key)))
  process.exit(70);
${commandManifestScript}
process.stdout.write(JSON.stringify({
  runtimeAvailable: Boolean(process.env.PATH && process.execPath),
  unrelatedPresent: Object.hasOwn(process.env, "AMBIENT_CREDENTIAL_CANARY"),
  tokenPresent: Object.hasOwn(process.env, "MCPVAL_TOKEN"),
  explicitToken: process.env.MCPVAL_TOKEN === "synthetic-explicit",
  signingPresent: Object.hasOwn(process.env, "MCPVAL_ATTESTATION_PRIVATE_KEY_PEM")
}));
`, "utf8");
  const environment = {
    [config.cliPathEnvVar]: cli,
    AMBIENT_CREDENTIAL_CANARY: "synthetic-unrelated",
    MCPVAL_TOKEN: "synthetic-ambient",
    MCPVAL_ATTESTATION_PRIVATE_KEY_PEM: "synthetic-signing",
  };
  const previous = new Map(Object.keys(environment).map(key => [key, process.env[key]]));
  Object.assign(process.env, environment);
  try {
    const probe = await getCliAvailability();
    assert.equal(probe.exitCode, 0);
    assert.deepEqual(JSON.parse(probe.stdout), {
      runtimeAvailable: true, unrelatedPresent: false, tokenPresent: false, explicitToken: false, signingPresent: false,
    });
    const assessment = await runCli({ command: "validate", cliPath: probe.cliPath }, { MCPVAL_TOKEN: "synthetic-explicit" });
    assert.equal(assessment.exitCode, 0);
    assert.deepEqual(JSON.parse(assessment.stdout), {
      runtimeAvailable: true, unrelatedPresent: false, tokenPresent: true, explicitToken: true, signingPresent: true,
    });
    assert.ok(process.env.MCPVAL_TOKEN === "synthetic-ambient");
    const health = await runCli({ command: "health-check", cliPath: probe.cliPath });
    assert.equal(health.exitCode, 0);
    assert.deepEqual(JSON.parse(health.stdout), {
      runtimeAvailable: true, unrelatedPresent: false, tokenPresent: true, explicitToken: false, signingPresent: false,
    });
  } finally {
    for (const [key, value] of previous) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
  }
});

test("CLI availability binds an absolute executable despite a later override change", async () => {
  const cli = await createMockCli();
  const previous = process.env[config.cliPathEnvVar];
  try {
    process.env[config.cliPathEnvVar] = cli;
    const availability = await getCliAvailability();
    assert.equal(availability.exitCode, 0);
    assert.ok(availability.cliPath);
    process.env[config.cliPathEnvVar] = "/nonexistent/replacement";
    const result = await runCli({ command: "health-check", cliPath: availability.cliPath });
    assert.equal(result.exitCode, 0);
    assert.deepEqual(JSON.parse(result.stdout).args, ["health-check"]);
    process.env[config.cliPathEnvVar] = dirname(cli);
    assert.throws(() => resolveCliPath(), /MCPVAL_CLI_PATH/);
    if (process.platform !== "win32") {
      process.env[config.cliPathEnvVar] = cli;
      await chmod(cli, 0o644);
      assert.throws(() => resolveCliPath(), /MCPVAL_CLI_PATH/);
    }
  } finally {
    if (previous === undefined) delete process.env[config.cliPathEnvVar];
    else process.env[config.cliPathEnvVar] = previous;
  }
});

for (const layout of ["flat", "bundle", "staging", "multiple", "missing", "exact-limit", "oversized", "hidden", "empty-object", "unrelated", "future-major", "invalid-version", "legacy-v1", "legacy-2", "malformed", "duplicate"]) {
  test(`runCli admits only one completed result: ${layout}`, async () => {
    const mockCliPath = await createMockCli();
    const previousCliPath = process.env[config.cliPathEnvVar];
    process.env[config.cliPathEnvVar] = mockCliPath;
    try {
      const result = await runCli({ command: "validate", args: ["--mock-layout", layout], captureResultJson: true });
      const accepted = layout === "flat" || layout === "bundle" || layout === "exact-limit" || layout === "legacy-2";
      assert.equal(result.exitCode, accepted ? 0 : 70);
      assert.deepEqual(result.resultJson, accepted
        ? layout === "legacy-2" ? { ...canonicalResult, documentSchemaVersion: "2.3.0" } : canonicalResult : undefined);
      const invocation = JSON.parse(result.stdout) as { outputDir: string };
      assert.equal(existsSync(dirname(invocation.outputDir)), false);
    } finally {
      if (previousCliPath) process.env[config.cliPathEnvVar] = previousCliPath;
      else delete process.env[config.cliPathEnvVar];
    }
  });
}

test("rejected canonical results retain a typed cause, numeric exits and cleanup without durable handles", async () => {
  const cli = await createMockCli();
  for (const [layout, code] of [
    ["oversized", "CLI_RESULT_TOO_LARGE"], ["malformed", "CLI_RESULT_INVALID_JSON"],
    ["duplicate", "CLI_RESULT_INVALID_JSON"], ["future-major", "CLI_RESULT_UNSUPPORTED"],
    ["missing", "CLI_RESULT_MISSING"], ["multiple", "CLI_RESULT_AMBIGUOUS"],
  ]) {
    for (const exit of [0, 2, 124]) {
      const result = await runCli({ command: "validate", cliPath: cli, captureResultJson: true,
        args: ["--mock-layout", layout, "--mock-exit-code", String(exit)] });
      assert.equal(result.exitCode, exit === 0 ? 70 : exit);
      assert.equal(result.resultError?.code, code);
      assert.equal(result.resultJson, undefined);
      assert.equal(result.artifacts, undefined);
      assert.match(result.resultError!.message, /No durable report references|Run the CLI directly/);
      assert.doesNotMatch(result.resultError!.message, /synthetic-private-marker/);
      const { outputDir } = JSON.parse(result.stdout);
      assert.equal(existsSync(dirname(outputDir)), false);
    }
  }
});

test("oversized canonical results remain explicit and unretained with durable storage enabled", async () => {
  const cli = await createMockCli();
  const store = await realpath(await mkdtemp(join(tmpdir(), "mcpval-result-rejection-store-")));
  temporaryRoots.push(store);
  for (const exit of [0, 2]) {
    const script = `
      import { runCli } from ${JSON.stringify(new URL("../src/cli-runner.ts", import.meta.url).href)};
      import { config } from ${JSON.stringify(new URL("../src/config.ts", import.meta.url).href)};
      if (!config.artifactStore) throw new Error("Store was not enabled.");
      const result = await runCli({ command: "validate", cliPath: ${JSON.stringify(cli)}, captureResultJson: true,
        args: ["--mock-layout", "oversized", "--mock-exit-code", "${exit}"] });
      console.log(JSON.stringify(result));
    `;
    const { stdout } = await promisify(execFile)(process.execPath, ["--import", "tsx", "--input-type=module", "-e", script],
      { env: { ...process.env, MCPVAL_ARTIFACT_DIRECTORY: store } });
    const result = JSON.parse(stdout);
    assert.equal(result.exitCode, exit === 0 ? 70 : exit);
    assert.equal(result.resultError?.code, "CLI_RESULT_TOO_LARGE");
    assert.equal(result.artifacts, undefined);
    assert.deepEqual(await readdir(store), [".store-id"], "Rejected evidence must not enter the artifact store");
    const { outputDir } = JSON.parse(result.stdout);
    assert.equal(existsSync(dirname(outputDir)), false);
  }
});

test("runCli passes secrets via config and not argv", async () => {
  const mockCliPath = await createMockCli();
  const previousCliPath = process.env[config.cliPathEnvVar];
  process.env[config.cliPathEnvVar] = mockCliPath;

  try {
    const result = await runCli({
      command: "validate",
      args: ["--policy", "strict"],
      configJson: {
        server: {
          endpoint: "https://example.test/mcp",
          authentication: {
            type: "bearer",
            token: "super-secret-token",
          },
        },
      },
      captureResultJson: true,
    });

    const invocation = JSON.parse(result.stdout) as {
      args: string[];
      configPath: string;
      configJson: { server: { authentication: { token: string } } };
    };

    assert.equal(result.exitCode, 0);
    assert.deepEqual(result.resultJson, canonicalResult);
    assert.ok(invocation.args.includes("--config"));
    assert.ok(invocation.args.includes("--output"));
    assert.ok(!invocation.args.includes("super-secret-token"));
    assert.equal(invocation.configJson.server.authentication.token, "super-secret-token");
    assert.equal(existsSync(invocation.configPath), false);
    assert.equal(existsSync(dirname(invocation.configPath)), false);
  } finally {
    if (previousCliPath) {
      process.env[config.cliPathEnvVar] = previousCliPath;
    } else {
      delete process.env[config.cliPathEnvVar];
    }
  }
});

test("runCli keeps generated bearer tokens out of argv", async () => {
  const mockCliPath = await createMockCli();
  const previousCliPath = process.env[config.cliPathEnvVar];
  process.env[config.cliPathEnvVar] = mockCliPath;

  const tokenArbitrary = fc
    .array(fc.constantFrom(..."ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._~-"), { minLength: 1, maxLength: 64 })
    .map((chars) => chars.join(""));

  try {
    await fc.assert(
      fc.asyncProperty(tokenArbitrary, async (token) => {
        const result = await runCli({
          command: "validate",
          args: ["--policy", "balanced"],
          configJson: {
            server: {
              endpoint: "https://example.test/mcp",
              authentication: {
                type: "bearer",
                token,
              },
            },
          },
        });

        const invocation = JSON.parse(result.stdout) as {
          args: string[];
          configPath: string;
          configJson: { server: { authentication: { token: string } } };
        };

        assert.equal(result.exitCode, 0);
        assert.equal(invocation.configJson.server.authentication.token, token);
        assert.ok(!invocation.args.includes(token));
        assert.equal(existsSync(invocation.configPath), false);
        assert.equal(existsSync(dirname(invocation.configPath)), false);
      }),
      { numRuns: 25, seed: 5063504 },
    );
  } finally {
    if (previousCliPath) {
      process.env[config.cliPathEnvVar] = previousCliPath;
    } else {
      delete process.env[config.cliPathEnvVar];
    }
  }
});

test("runCli does not append output for discover", async () => {
  const mockCliPath = await createMockCli();
  const previousCliPath = process.env[config.cliPathEnvVar];
  process.env[config.cliPathEnvVar] = mockCliPath;

  try {
    const result = await runCli({
      command: "discover",
      args: ["--format", "json"],
      configJson: {
        server: {
          endpoint: "https://example.test/mcp",
        },
      },
    });

    const invocation = JSON.parse(result.stdout) as { args: string[] };

    assert.equal(result.exitCode, 0);
    assert.ok(!invocation.args.includes("--output"));
  } finally {
    if (previousCliPath) {
      process.env[config.cliPathEnvVar] = previousCliPath;
    } else {
      delete process.env[config.cliPathEnvVar];
    }
  }
});

test("runCli preserves result artifacts on non-zero validate exit", async () => {
  const mockCliPath = await createMockCli();
  const previousCliPath = process.env[config.cliPathEnvVar];
  process.env[config.cliPathEnvVar] = mockCliPath;

  try {
    const result = await runCli(
      {
        command: "validate",
        args: ["--mock-exit-code", "2"],
        configJson: {
          server: {
            endpoint: "https://example.test/mcp",
          },
        },
        captureResultJson: true,
      },
    );

    assert.equal(result.exitCode, 2);
    assert.deepEqual(result.resultJson, canonicalResult);
  } finally {
    if (previousCliPath) {
      process.env[config.cliPathEnvVar] = previousCliPath;
    } else {
      delete process.env[config.cliPathEnvVar];
    }
  }
});

test("pre-launch cancellation and configuration failure leave no temporary artifacts", async () => {
  const mockCliPath = await createMockCli();
  const root = await mkdtemp(join(tmpdir(), "mcpval-runner-isolation-"));
  temporaryRoots.push(root);
  const keys = [config.cliPathEnvVar, "TMPDIR", "TMP", "TEMP"];
  const previous = new Map(keys.map(key => [key, process.env[key]]));
  process.env[config.cliPathEnvVar] = mockCliPath;
  for (const key of ["TMPDIR", "TMP", "TEMP"]) process.env[key] = root;
  try {
    const cancellation = new AbortController();
    cancellation.abort();
    const cancelled = await runCli({ command: "validate", signal: cancellation.signal });
    assert.equal(cancelled.exitCode, 124);
    assert.equal(cancelled.stdout, "");
    assert.deepEqual(await readdir(root), []);
    const invalid = await runCli({ command: "validate", configJson: { toJSON() { throw new Error("synthetic-config-canary"); } } });
    assert.equal(invalid.exitCode, 70);
    assert.ok(!invalid.stderr.includes("synthetic-config-canary"));
    assert.deepEqual(await readdir(root), []);
  } finally {
    for (const [key, value] of previous) {
      if (value === undefined) delete process.env[key]; else process.env[key] = value;
    }
  }
});

test("CLI output budget terminates the owned process and retains bounded output", { timeout: 15_000 }, async () => {
  const root = await mkdtemp(join(tmpdir(), "mcpval-output-bound-"));
  temporaryRoots.push(root);
  const script = join(root, "flood.mjs");
  await writeFile(script, `#!/usr/bin/env node\nconst args = process.argv.slice(2);\n${commandManifestScript}\nprocess.stdout.write("x".repeat(${config.maximumCliOutputBytes + 65536})); setInterval(() => {}, 1000);\n`);
  await chmod(script, 0o755);
  const previous = process.env[config.cliPathEnvVar];
  process.env[config.cliPathEnvVar] = script;
  try {
    const result = await runCli({ command: "validate" });
    assert.equal(result.exitCode, 70);
    assert.ok(Buffer.byteLength(result.stdout) <= config.maximumCliOutputBytes);
    assert.match(result.stderr, /output exceeded/);
  } finally {
    if (previous === undefined) delete process.env[config.cliPathEnvVar]; else process.env[config.cliPathEnvVar] = previous;
  }
});

test("normalizeCliExitCode preserves stable numeric exits and maps wrapper failures", () => {
  assert.equal(normalizeCliExitCode({ code: 75 }), 75);
  assert.equal(normalizeCliExitCode({ killed: true }), 124);
  assert.equal(normalizeCliExitCode({ code: "ENOENT" }), 70);
  assert.equal(normalizeCliExitCode({}), 70);
});