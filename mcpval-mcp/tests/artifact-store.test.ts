import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import filesystem, { chmod, link, lstat, mkdir, open, readFile, readdir, rename, rm, symlink, utimes, writeFile } from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import { basename, dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import test, { after, before } from "node:test";
import { ArtifactStore, ArtifactStoreError, type ArtifactStoreOptions, type StoredArtifact } from "../src/artifact-store.js";
import { writeActionBundle } from "../../scripts/tests/fixtures/action-artifacts.mjs";

const originalCwd = process.cwd();
const testDirectory = resolve(`.artifact-store-tests-${randomBytes(8).toString("hex")}`);
const sourceModule = fileURLToPath(new URL("../src/artifact-store.ts", import.meta.url));
const loader = fileURLToPath(new URL("../node_modules/tsx/dist/loader.mjs", import.meta.url));
let sequence = 0;

before(async () => {
  await mkdir(testDirectory, { mode: 0o700 });
  await mkdir(join(testDirectory, "work"), { mode: 0o700 });
  // Production roots must be outside cwd. Keep all test data in this repository,
  // with an isolated working directory beside (not containing) the storage roots.
  process.chdir(join(testDirectory, "work"));
});
after(async () => {
  process.chdir(originalCwd);
  await rm(testDirectory, { recursive: true, force: true });
});

async function setup(overrides: Partial<ArtifactStoreOptions> = {}, exitCode = 0, termination = "succeeded") {
  const base = join(testDirectory, `case-${++sequence}`);
  const root = join(base, "store"), output = join(base, "output");
  await mkdir(base, { mode: 0o700 });
  await mkdir(root, { mode: 0o700 });
  await mkdir(output, { mode: 0o700 });
  const options: ArtifactStoreOptions = { root, retentionSeconds: 60, maximumBytes: 1024 * 1024,
    maximumBundles: 10, maximumArtifactBytes: 512 * 1024, ...overrides };
  const fixture = await writeActionBundle(output, exitCode, termination);
  return { root, output, options, fixture, store: new ArtifactStore(options) };
}

function errorCode(code: string) {
  return (error: unknown) => {
    assert.ok(error instanceof ArtifactStoreError);
    assert.equal(error.code, code);
    assert.equal(error.message, `Artifact storage operation failed (${code}).`);
    assert.ok(!error.message.includes(testDirectory));
    return true;
  };
}

function storedPath(root: string, artifact: StoredArtifact, bundleName = "mcp-validation-fixture") {
  return join(root, artifact.artifactId.split(".")[1], bundleName, artifact.name);
}

async function interceptStaging(
  root: string,
  beforeCopy: () => void | Promise<void>,
  operation: () => Promise<void>,
) {
  const originalMkdir = filesystem.mkdir;
  let intercepted = 0;
  filesystem.mkdir = (async (...args: Parameters<typeof mkdir>) => {
    const result = await originalMkdir(...args);
    const [path] = args;
    if (typeof path === "string" && dirname(path) === root && basename(path).startsWith(".pending-")) {
      intercepted++;
      // The real staging directory exists, but retain cannot copy until this interception returns.
      await beforeCopy();
    }
    return result;
  }) as typeof mkdir;
  syncBuiltinESMExports();
  try { await operation(); }
  finally {
    filesystem.mkdir = originalMkdir;
    syncBuiltinESMExports();
  }
  assert.equal(intercepted, 1);
}

test("retains only verified native artifacts with exact bytes and durable shared-root identity", async () => {
  const { root, output, options, fixture, store } = await setup();
  const report = Buffer.from("<!doctype html><html><body>redacted report ✓</body></html>\n");
  const name = "fixture-report.html";
  await writeFile(join(fixture.bundle, name), report);
  fixture.audit.artifactPaths.push(name);
  fixture.audit.digests.artifactsSha256[name] = createHash("sha256").update(report).digest("hex");
  const auditBytes = Buffer.from(`${JSON.stringify(fixture.audit, null, 2)}\n`);
  await writeFile(fixture.auditPath, auditBytes);
  await writeFile(join(output, "do-not-persist.log"), "private CLI output");
  const artifacts = await store.retain(output, 0);
  assert.equal(artifacts.length, 3);
  const restarted = new ArtifactStore(options);
  for (const artifact of artifacts) {
    assert.match(artifact.artifactId, /^[a-f0-9]{32}\.[a-f0-9]{64}\.[a-f0-9]{32}$/);
    assert.equal(artifact.uri, `mcpval://artifacts/${artifact.artifactId}`);
    assert.equal(artifact.validationId, "fixture-run");
    assert.ok(Date.parse(artifact.expiresAt) > Date.now());
    const result = await restarted.read(artifact.artifactId);
    assert.deepEqual(result.artifact, artifact);
    assert.deepEqual(result.bytes, await readFile(join(fixture.bundle, artifact.name)));
    assert.equal(artifact.sha256, createHash("sha256").update(result.bytes).digest("hex"));
    assert.equal(artifact.sizeBytes, result.bytes.length);
    if (process.platform !== "win32") assert.equal((await lstat(storedPath(root, artifact))).mode & 0o777, 0o600);
  }
  const storedReport = artifacts.find(artifact => artifact.name === name)!;
  assert.equal(storedReport.mimeType, "text/html");
  assert.deepEqual((await restarted.read(storedReport.artifactId)).bytes, report);
  assert.deepEqual((await restarted.read(artifacts.find(artifact => artifact.name.endsWith("-audit.json"))!.artifactId)).bytes, auditBytes);
  assert.ok(!(await readdir(root)).some(name => name.startsWith(".pending") || name === ".lock"));
  await rm(output, { recursive: true });
  assert.deepEqual((await restarted.read(storedReport.artifactId)).bytes, report);
});

for (const [exitCode, termination] of [[1, "succeeded"], [2, "succeeded"], [124, "cancelled"]] as const) {
  test(`retains committed ${termination} evidence without rewriting exit ${exitCode}`, async () => {
    const { output, store, fixture } = await setup({}, exitCode, termination);
    const artifacts = await store.retain(output, exitCode);
    const audit = artifacts.find(file => file.name.endsWith("-audit.json"))!;
    assert.deepEqual((await store.read(audit.artifactId)).bytes, await readFile(fixture.auditPath));
    await assert.rejects(store.retain(output, 0), errorCode("INVALID_BUNDLE"));
  });
}

test("disabled/missing options never create a fallback root", async () => {
  assert.throws(() => new ArtifactStore(undefined as unknown as ArtifactStoreOptions), errorCode("INVALID_OPTIONS"));
  const { options } = await setup();
  for (const change of [
    { root: "" }, { root: "relative" }, { root: `${options.root}/..` },
    { retentionSeconds: 0 }, { retentionSeconds: 365 * 86400 + 1 }, { retentionSeconds: NaN },
    { maximumBytes: 0 }, { maximumBytes: 1024 ** 3 + 1 }, { maximumBytes: 1.5 },
    { maximumBundles: 0 }, { maximumBundles: 10_001 }, { maximumArtifactBytes: 0 },
    { maximumArtifactBytes: 64 * 1024 * 1024 + 1 }, { maximumArtifactBytes: options.maximumBytes + 1 },
  ]) assert.throws(() => new ArtifactStore({ ...options, ...change }), errorCode("INVALID_OPTIONS"));
  assert.throws(() => new ArtifactStore({ ...options, root: join(testDirectory, "absent") }), errorCode("INVALID_ROOT"));
  assert.throws(() => new ArtifactStore({ ...options, root: process.cwd() }), errorCode("INVALID_ROOT"));
  const child = join(process.cwd(), "child-store");
  await mkdir(child, { mode: 0o700 });
  assert.throws(() => new ArtifactStore({ ...options, root: child }), errorCode("INVALID_ROOT"));
});

test("rejects root aliases, relaxed POSIX permissions and identity replacement", async () => {
  const { options, root, output, store } = await setup();
  const alias = `${root}-alias`;
  await symlink(root, alias, process.platform === "win32" ? "junction" : "dir");
  assert.throws(() => new ArtifactStore({ ...options, root: alias }), errorCode("CORRUPT"));
  if (process.platform !== "win32") {
    await chmod(root, 0o755);
    assert.throws(() => new ArtifactStore(options), errorCode("CORRUPT"));
    await assert.rejects(store.retain(output, 0), errorCode("CORRUPT"));
    await chmod(root, 0o700);
  }
  await writeFile(join(root, ".store-id"), `${"f".repeat(32)}\n`, { mode: 0o600 });
  await assert.rejects(store.retain(output, 0), errorCode("INVALID_ROOT"));
});

test("root inode replacement is detected on every use", async () => {
  const { root, output, store } = await setup();
  await rename(root, `${root}-original`);
  await mkdir(root, { mode: 0o700 });
  await assert.rejects(store.retain(output, 0), errorCode("INVALID_ROOT"));
});

test("foreign store IDs and malformed locators fail before file lookup", async () => {
  const first = await setup(), second = await setup();
  const [artifact] = await first.store.retain(first.output, 0);
  await assert.rejects(second.store.read(artifact.artifactId), errorCode("FOREIGN_STORE"));
  for (const id of ["../private", artifact.uri, `${artifact.artifactId}/../manifest.json`, "%2e%2e", "a".repeat(10000)])
    await assert.rejects(first.store.read(id), errorCode("INVALID_ID"));
  const [storeId] = artifact.artifactId.split(".");
  await assert.rejects(first.store.read(`${storeId}.${"0".repeat(64)}.${"0".repeat(32)}`), errorCode("NOT_FOUND"));
  await assert.rejects(first.store.read(artifact.artifactId.slice(0, -32) + "0".repeat(32)), errorCode("NOT_FOUND"));
});

test("payload and manifest tampering fail without disclosing bytes", async () => {
  const payload = await setup();
  const [artifact] = await payload.store.retain(payload.output, 0);
  const path = storedPath(payload.root, artifact);
  const bytes = await readFile(path);
  bytes[0] ^= 1;
  await writeFile(path, bytes);
  await assert.rejects(payload.store.read(artifact.artifactId), errorCode("CORRUPT"));
  const metadata = await setup();
  const [second] = await metadata.store.retain(metadata.output, 0);
  const manifest = join(metadata.root, second.artifactId.split(".")[1], "manifest.json");
  await writeFile(manifest, '{"private":"canary"}');
  await assert.rejects(metadata.store.read(second.artifactId), errorCode("CORRUPT"));
});

for (const missing of ["payload", "manifest"] as const) {
  test(`missing ${missing} inside an existing bundle is corruption, not an unknown ID`, async () => {
    const { root, output, store } = await setup();
    const [artifact] = await store.retain(output, 0);
    await rm(missing === "payload" ? storedPath(root, artifact) :
      join(root, artifact.artifactId.split(".")[1], "manifest.json"));
    await assert.rejects(store.read(artifact.artifactId), errorCode("CORRUPT"));
  });
}

for (const variant of ["path", "depth", "duplicate", "expiry", "extra"] as const) {
  test(`rejects content-addressed but malformed manifest: ${variant}`, async () => {
    const { root, output, store } = await setup();
    const [artifact] = await store.retain(output, 0);
    const [storeId, originalHash, fileId] = artifact.artifactId.split(".");
    const original = join(root, originalHash);
    const manifest = JSON.parse(await readFile(join(original, "manifest.json"), "utf8"));
    if (variant === "path") manifest.files[0].name = "../.store-id";
    if (variant === "expiry") manifest.expiresAt = "tomorrow";
    if (variant === "extra") manifest.untrusted = "unknown";
    if (variant === "duplicate") manifest.files.push(manifest.files[0]);
    const bytes = Buffer.from(variant === "depth" ? '{"a":'.repeat(10) + "0" + "}".repeat(10) : JSON.stringify(manifest));
    const hash = createHash("sha256").update(bytes).digest("hex");
    await writeFile(join(original, "manifest.json"), bytes);
    await rename(original, join(root, hash));
    await assert.rejects(store.read(`${storeId}.${hash}.${fileId}`), errorCode("CORRUPT"));
  });
}

for (const variant of ["symlink", "hardlink", "directory"] as const) {
  test(`rejects ${variant} native payload before verification`, async () => {
    const { output, store, fixture } = await setup();
    if (variant === "hardlink") await link(fixture.resultPath, join(output, "result-link"));
    else {
      await rm(fixture.resultPath);
      if (variant === "symlink") await symlink(fixture.auditPath, fixture.resultPath);
      else await mkdir(fixture.resultPath);
    }
    await assert.rejects(store.retain(output, 0), errorCode("CORRUPT"));
  });
}

test("rejects source symlink ancestors and altered audit digests", async () => {
  const { output, store, fixture } = await setup();
  const alias = `${output}-alias`;
  await symlink(output, alias, process.platform === "win32" ? "junction" : "dir");
  await assert.rejects(store.retain(alias, 0), errorCode("CORRUPT"));
  fixture.audit.digests.artifactsSha256["fixture-result.json"] = "0".repeat(64);
  await writeFile(fixture.auditPath, JSON.stringify(fixture.audit));
  await assert.rejects(store.retain(output, 0), errorCode("INVALID_BUNDLE"));
  await writeFile(fixture.auditPath, "malformed-private-canary");
  await assert.rejects(store.retain(output, 0), errorCode("INVALID_BUNDLE"));
});

for (const variant of ["symlink", "hardlink", "extra"] as const) {
  test(`stored ${variant} entries are not served or silently cleaned`, async () => {
    const { root, output, store } = await setup();
    const [artifact] = await store.retain(output, 0);
    const path = storedPath(root, artifact);
    if (variant === "extra") await writeFile(join(root, artifact.artifactId.split(".")[1], "unknown"), "private");
    else if (variant === "hardlink") await link(path, `${path}.link`);
    else { await rm(path); await symlink(join(root, ".store-id"), path); }
    await assert.rejects(store.read(artifact.artifactId), errorCode(variant === "extra" ? "QUOTA" : "CORRUPT"));
    assert.ok(await lstat(path));
  });
}

test("expiry is enforced offline; opportunistic cleanup reclaims only intact owned bundles", async () => {
  const { root, output, store } = await setup({ retentionSeconds: 1, maximumBundles: 1 });
  const [artifact] = await store.retain(output, 0);
  await new Promise(resolve => setTimeout(resolve, Math.max(0, Date.parse(artifact.expiresAt) - Date.now()) + 20));
  await assert.rejects(store.read(artifact.artifactId), errorCode("EXPIRED"));
  assert.ok(await lstat(storedPath(root, artifact)));
  const [replacement] = await store.retain(output, 0);
  assert.notEqual(replacement.artifactId, artifact.artifactId);
  await assert.rejects(store.read(artifact.artifactId), errorCode("NOT_FOUND"));
  assert.equal((await readdir(root)).filter(name => /^[a-f0-9]{64}$/.test(name)).length, 1);
});

test("corrupt expired bundles and unknown root entries require operator intervention", async () => {
  const { root, output, store } = await setup({ retentionSeconds: 1 });
  const [artifact] = await store.retain(output, 0);
  const path = storedPath(root, artifact), bytes = await readFile(path);
  bytes[0] ^= 1;
  await writeFile(path, bytes);
  await new Promise(resolve => setTimeout(resolve, Math.max(0, Date.parse(artifact.expiresAt) - Date.now()) + 20));
  await assert.rejects(store.retain(output, 0), errorCode("CORRUPT"));
  assert.deepEqual(await readFile(path), bytes);
  const unknown = await setup();
  await writeFile(join(unknown.root, "unowned-secret"), "private");
  await assert.rejects(unknown.store.retain(unknown.output, 0), errorCode("CORRUPT"));
  assert.equal(await readFile(join(unknown.root, "unowned-secret"), "utf8"), "private");
});

test("aggregate, per-file and bundle admission quotas are enforced", async () => {
  const count = await setup({ maximumBundles: 1 });
  const first = await count.store.retain(count.output, 0);
  await assert.rejects(count.store.retain(count.output, 0), errorCode("QUOTA"));
  assert.ok((await count.store.read(first[0].artifactId)).bytes.length > 0);
  const aggregate = await setup({ maximumBytes: 1500, maximumArtifactBytes: 1500 });
  await assert.rejects(aggregate.store.retain(aggregate.output, 0), errorCode("QUOTA"));
  const perFile = await setup({ maximumArtifactBytes: 128 });
  await assert.rejects(perFile.store.retain(perFile.output, 0), errorCode("QUOTA"));
  assert.deepEqual(await readdir(perFile.root), [".store-id"]);
  const huge = await setup();
  const handle = await open(huge.fixture.resultPath, "w");
  try { await handle.truncate(huge.options.maximumBytes * 10); } finally { await handle.close(); }
  await assert.rejects(huge.store.retain(huge.output, 0), errorCode("QUOTA"));
});

test("same-root concurrent admission cannot race quotas", async () => {
  const { output, options, store, root } = await setup({ maximumBundles: 1 });
  const second = new ArtifactStore(options);
  const outcomes = await Promise.allSettled([store.retain(output, 0), second.retain(output, 0)]);
  assert.equal(outcomes.filter(result => result.status === "fulfilled").length, 1);
  const rejected = outcomes.find(result => result.status === "rejected") as PromiseRejectedResult;
  assert.ok(errorCode("QUOTA")(rejected.reason));
  assert.equal((await readdir(root)).filter(name => /^[a-f0-9]{64}$/.test(name)).length, 1);
});

test("cross-process writers share the same bounded lock and quota", async () => {
  const { output, options, root } = await setup({ maximumBundles: 1 });
  const script = `
    import { ArtifactStore } from ${JSON.stringify(pathToFileURL(sourceModule).href)};
    try {
      const result = await new ArtifactStore(${JSON.stringify(options)}).retain(${JSON.stringify(output)}, 0);
      console.log(JSON.stringify({ count: result.length }));
    } catch (error) { console.log(JSON.stringify({ code: error.code })); }
  `;
  async function child() {
    return new Promise<{ count?: number; code?: string }>((resolve, reject) => {
      const process = spawn(globalThis.process.execPath, ["--import", pathToFileURL(loader).href, "--input-type=module", "-e", script],
        { cwd: globalThis.process.cwd(), stdio: ["ignore", "pipe", "pipe"] });
      let stdout = "", stderr = "";
      process.stdout.on("data", bytes => { stdout += bytes; });
      process.stderr.on("data", bytes => { stderr += bytes; });
      process.once("error", reject);
      process.once("close", code => {
        try { assert.equal(code, 0, stderr); resolve(JSON.parse(stdout)); } catch (error) { reject(error); }
      });
    });
  }
  const results = await Promise.all([child(), child()]);
  assert.equal(results.filter(result => result.count === 2).length, 1);
  assert.equal(results.filter(result => result.code === "QUOTA").length, 1);
  assert.equal((await readdir(root)).filter(name => /^[a-f0-9]{64}$/.test(name)).length, 1);
});

test("cancellation is generic, bounded, and does not publish or reclaim another writer's lock", async () => {
  const { root, output, store } = await setup();
  const signal = AbortSignal.abort(new Error("private-cancellation-canary"));
  await assert.rejects(store.retain(output, 0, signal), errorCode("CANCELLED"));
  await assert.rejects(store.read("invalid", signal), errorCode("CANCELLED"));
  assert.deepEqual(await readdir(root), [".store-id"]);
  await mkdir(join(root, ".lock"), { mode: 0o700 });
  const controller = new AbortController();
  const cancel = setTimeout(() => controller.abort("private"), 30);
  try { await assert.rejects(store.retain(output, 0, controller.signal), errorCode("CANCELLED")); }
  finally { clearTimeout(cancel); }
  assert.ok((await lstat(join(root, ".lock"))).isDirectory());
  await assert.rejects(store.retain(output, 0), errorCode("BUSY"));
});

test("cancellation during staging removes only the operation's private reservation", async () => {
  const { root, output, store } = await setup();
  const controller = new AbortController();
  await interceptStaging(root,
    () => controller.abort("private-cancellation-canary"),
    () => assert.rejects(store.retain(output, 0, controller.signal), errorCode("CANCELLED")));
  assert.deepEqual(await readdir(root), [".store-id"]);
});

test("source mutation racing publication never changes admitted byte identity", async () => {
  const { root, output, store, fixture } = await setup();
  const admitted = await readFile(fixture.resultPath);
  await interceptStaging(root, async () => {
    fixture.result.changedAfterVerification = "untrusted replacement";
    const bytes = JSON.stringify(fixture.result);
    fixture.audit.digests.artifactsSha256["fixture-result.json"] = createHash("sha256").update(bytes).digest("hex");
    await writeFile(fixture.resultPath, bytes);
    await writeFile(fixture.auditPath, JSON.stringify(fixture.audit));
  }, () => assert.rejects(store.retain(output, 0), errorCode("INVALID_BUNDLE")));
  assert.notDeepEqual(await readFile(fixture.resultPath), admitted);
  assert.deepEqual(await readdir(root), [".store-id"]);
});

test("stale locks and leftover staging fail closed without automatic deletion", async () => {
  const { root, output, store } = await setup();
  const lock = join(root, ".lock");
  await mkdir(lock, { mode: 0o700 });
  const old = new Date(Date.now() - 31_000);
  await utimes(lock, old, old);
  await assert.rejects(store.retain(output, 0), errorCode("STALE_LOCK"));
  assert.ok(await lstat(lock));
  await rm(lock, { recursive: true });
  const stage = join(root, `.pending-${"a".repeat(32)}`);
  await mkdir(stage, { mode: 0o700 });
  await writeFile(join(stage, "unknown"), "operator recovery required");
  await assert.rejects(store.retain(output, 0), errorCode("STALE_STAGING"));
  assert.equal(await readFile(join(stage, "unknown"), "utf8"), "operator recovery required");
});
