import { createHash, randomBytes } from "node:crypto";
import {
  closeSync, constants, fstatSync, fsyncSync, lstatSync, mkdirSync, openSync, readSync,
  realpathSync, renameSync, rmdirSync, unlinkSync, writeFileSync, type Stats,
} from "node:fs";
import { lstat, mkdir, open, opendir, realpath, rename, rmdir, unlink } from "node:fs/promises";
import { basename, dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { inspectCommittedArtifacts } from "./artifact-integrity.mjs";

export interface ArtifactStoreOptions {
  root: string;
  retentionSeconds: number;
  maximumBytes: number;
  maximumBundles: number;
  maximumArtifactBytes: number;
}

export class ArtifactStoreError extends Error {
  constructor(public readonly code: string) {
    super(`Artifact storage operation failed (${code}).`);
    this.name = "ArtifactStoreError";
  }
}

export interface StoredArtifact {
  artifactId: string;
  uri: string;
  name: string;
  mimeType: string;
  sizeBytes: number;
  sha256: string;
  expiresAt: string;
  validationId: string;
}

interface Subject {
  fileId: string;
  name: string;
  mimeType: string;
  sizeBytes: number;
  sha256: string;
}
interface Manifest {
  version: 1;
  storeId: string;
  bundleName: string;
  validationId: string;
  createdAt: string;
  expiresAt: string;
  files: Subject[];
}

const maximumFiles = 64;
const maximumManifestBytes = 64 * 1024;
const maximumRetentionSeconds = 365 * 24 * 60 * 60;
const hex32 = /^[a-f0-9]{32}$/;
const hex64 = /^[a-f0-9]{64}$/;
const safeName = /^[A-Za-z0-9][A-Za-z0-9._-]{0,255}$/;
const fail = (code: string): never => { throw new ArtifactStoreError(code); };
function requireValue(value: unknown, code = "CORRUPT"): asserts value {
  if (!value) fail(code);
}
const digest = (bytes: Buffer) => createHash("sha256").update(bytes).digest("hex");
const nonce = () => randomBytes(16).toString("hex");
const cancelled = (signal?: AbortSignal) => { if (signal?.aborted) fail("CANCELLED"); };
const privateMode = (info: Stats) => process.platform === "win32" ||
  (info.uid === process.getuid?.() && (info.mode & 0o077) === 0);
const sameFile = (a: Stats, b: Stats) => a.dev === b.dev && a.ino === b.ino;
const mime = (name: string) => name.endsWith(".html") ? "text/html" :
  name.endsWith(".md") ? "text/markdown" : name.endsWith(".json") ? "application/json" :
    name.endsWith(".xml") ? "application/xml" : "application/octet-stream";

function directory(info: Stats, privateRequired: boolean) {
  requireValue(info.isDirectory() && !info.isSymbolicLink() && (!privateRequired || privateMode(info)));
}

function regular(info: Stats, limit: number, privateRequired: boolean) {
  requireValue(info.isFile() && !info.isSymbolicLink() && info.nlink === 1 &&
    Number.isSafeInteger(info.size) && info.size >= 0 &&
    (!privateRequired || privateMode(info)));
  requireValue(info.size <= limit, "QUOTA");
}

async function names(path: string, maximum: number): Promise<string[]> {
  const found: string[] = [];
  for await (const entry of await opendir(path)) {
    requireValue(found.length < maximum, "QUOTA");
    found.push(entry.name);
  }
  return found.sort();
}

async function boundedRead(path: string, limit: number, privateRequired: boolean, signal?: AbortSignal) {
  cancelled(signal);
  const before = await lstat(path);
  regular(before, limit, privateRequired);
  const file = await open(path, constants.O_RDONLY | constants.O_NOFOLLOW);
  try {
    const opened = await file.stat();
    regular(opened, limit, privateRequired);
    requireValue(sameFile(before, opened) && before.size === opened.size);
    const bytes = Buffer.alloc(opened.size + 1);
    let length = 0;
    while (length < bytes.length) {
      cancelled(signal);
      const read = await file.read(bytes, length, Math.min(64 * 1024, bytes.length - length), null);
      if (read.bytesRead === 0) break;
      length += read.bytesRead;
    }
    const after = await file.stat();
    requireValue(length === opened.size && sameFile(opened, after) && after.size === opened.size &&
      after.mtimeMs === opened.mtimeMs && after.ctimeMs === opened.ctimeMs);
    cancelled(signal);
    return bytes.subarray(0, length);
  } finally { await file.close(); }
}

async function privateWrite(path: string, bytes: Buffer) {
  const file = await open(path, "wx", 0o600);
  try { await file.writeFile(bytes); await file.sync(); } finally { await file.close(); }
}

async function syncDirectory(path: string) {
  if (process.platform === "win32") return;
  const directory = await open(path, constants.O_RDONLY | constants.O_NOFOLLOW);
  try { await directory.sync(); } finally { await directory.close(); }
}

function parseManifest(bytes: Buffer): Manifest {
  const source = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  let depth = 0, quoted = false, escaped = false;
  for (const character of source) {
    if (quoted) {
      if (escaped) escaped = false;
      else if (character === "\\") escaped = true;
      else if (character === '"') quoted = false;
    } else if (character === '"') quoted = true;
    else if (character === "{" || character === "[") requireValue(++depth <= 8);
    else if (character === "}" || character === "]") depth--;
  }
  const value = JSON.parse(source) as Manifest;
  requireValue(value && value.version === 1 && hex32.test(value.storeId) &&
    typeof value.bundleName === "string" && safeName.test(value.bundleName) &&
    value.bundleName.startsWith("mcp-validation-") &&
    typeof value.validationId === "string" && value.validationId.length > 0 &&
    value.validationId.length <= 128 && !/[\u0000-\u001f\u007f]/u.test(value.validationId) &&
    typeof value.createdAt === "string" && typeof value.expiresAt === "string" &&
    Number.isFinite(Date.parse(value.createdAt)) && Number.isFinite(Date.parse(value.expiresAt)));
  const created = Date.parse(value.createdAt), expires = Date.parse(value.expiresAt);
  requireValue(new Date(created).toISOString() === value.createdAt &&
    new Date(expires).toISOString() === value.expiresAt && expires > created &&
    expires - created <= maximumRetentionSeconds * 1000 &&
    Array.isArray(value.files) && value.files.length > 0 && value.files.length <= maximumFiles);
  const fileIds = new Set<string>(), fileNames = new Set<string>();
  for (const file of value.files) {
    requireValue(file && typeof file.fileId === "string" && hex32.test(file.fileId) &&
      typeof file.name === "string" && safeName.test(file.name) &&
      file.mimeType === mime(file.name) && Number.isSafeInteger(file.sizeBytes) && file.sizeBytes >= 0 &&
      file.sizeBytes <= 64 * 1024 * 1024 && typeof file.sha256 === "string" && hex64.test(file.sha256) &&
      !fileIds.has(file.fileId) && !fileNames.has(file.name.toLowerCase()));
    fileIds.add(file.fileId);
    fileNames.add(file.name.toLowerCase());
  }
  // Only this exact serialization is minted; reject duplicate keys and unrecognized fields.
  const canonical: Manifest = {
    version: 1, storeId: value.storeId, bundleName: value.bundleName, validationId: value.validationId,
    createdAt: value.createdAt, expiresAt: value.expiresAt,
    files: value.files.map(({ fileId, name, mimeType, sizeBytes, sha256 }) => ({ fileId, name, mimeType, sizeBytes, sha256 })),
  };
  requireValue(JSON.stringify(canonical) === source);
  return canonical;
}

/** One operator and its admitted clients share this private root; IDs are not authorization. */
export class ArtifactStore {
  private readonly options: Readonly<ArtifactStoreOptions>;
  private readonly rootInfo: Stats;
  private readonly storeId: string;

  constructor(options: ArtifactStoreOptions) {
    try {
      requireValue(options && typeof options.root === "string" && isAbsolute(options.root) &&
        options.root === resolve(options.root), "INVALID_OPTIONS");
      for (const [value, maximum] of [
        [options.retentionSeconds, maximumRetentionSeconds],
        [options.maximumBytes, 1024 * 1024 * 1024],
        [options.maximumBundles, 10_000],
        [options.maximumArtifactBytes, 64 * 1024 * 1024],
      ]) requireValue(Number.isSafeInteger(value) && value >= 1 && value <= maximum, "INVALID_OPTIONS");
      requireValue(options.maximumArtifactBytes <= options.maximumBytes, "INVALID_OPTIONS");
      const cwd = realpathSync(process.cwd());
      const rel = relative(cwd, options.root);
      requireValue(rel !== "" && (rel === ".." || rel.startsWith(`..${sep}`) || isAbsolute(rel)), "INVALID_ROOT");
      this.options = Object.freeze({ ...options });
      this.rootInfo = lstatSync(options.root);
      directory(this.rootInfo, true);
      requireValue(realpathSync(options.root) === options.root, "INVALID_ROOT");
      const identity = join(options.root, ".store-id");
      try { lstatSync(identity); } catch (error) {
        if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
        const lock = join(options.root, ".lock");
        try { mkdirSync(lock, { mode: 0o700 }); } catch { fail("BUSY"); }
        const pending = join(options.root, `.identity-${nonce()}`);
        try {
          // Another constructor may have initialized the identity before we took the lock.
          try { lstatSync(identity); } catch (missing) {
            if ((missing as NodeJS.ErrnoException).code !== "ENOENT") throw missing;
            writeFileSync(pending, `${nonce()}\n`, { flag: "wx", mode: 0o600, flush: true });
            renameSync(pending, identity);
            if (process.platform !== "win32") {
              const root = openSync(options.root, constants.O_RDONLY | constants.O_NOFOLLOW);
              try { fsyncSync(root); } finally { closeSync(root); }
            }
          }
        } finally {
          try { unlinkSync(pending); } catch (error) {
            if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error;
          }
          rmdirSync(lock);
        }
      }
      const identityInfo = lstatSync(identity);
      regular(identityInfo, 33, true);
      const identityFile = openSync(identity, constants.O_RDONLY | constants.O_NOFOLLOW);
      let id: string;
      try {
        const info = fstatSync(identityFile);
        regular(info, 33, true);
        requireValue(sameFile(identityInfo, info));
        const bytes = Buffer.alloc(34);
        const length = readSync(identityFile, bytes);
        requireValue(length === 33);
        id = bytes.subarray(0, length).toString("utf8");
      } finally { closeSync(identityFile); }
      requireValue(/^[a-f0-9]{32}\n$/.test(id));
      this.storeId = id.trim();
    } catch (error) {
      if (error instanceof ArtifactStoreError) throw error;
      throw new ArtifactStoreError("INVALID_ROOT");
    }
  }

  private async checkRoot() {
    const info = await lstat(this.options.root);
    directory(info, true);
    requireValue(sameFile(info, this.rootInfo) && await realpath(this.options.root) === this.options.root, "INVALID_ROOT");
    const identity = await boundedRead(join(this.options.root, ".store-id"), 33, true);
    requireValue(identity.toString("utf8") === `${this.storeId}\n`, "INVALID_ROOT");
  }

  private async locked<T>(work: () => Promise<T>, signal?: AbortSignal): Promise<T> {
    const path = join(this.options.root, ".lock");
    let lock: Stats | undefined;
    try {
      const deadline = Date.now() + 1000;
      while (!lock) {
        cancelled(signal);
        await this.checkRoot();
        try { await mkdir(path, { mode: 0o700 }); lock = await lstat(path); }
        catch (error) {
          if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error;
          let existing: Stats;
          try { existing = await lstat(path); } catch (missing) {
            if ((missing as NodeJS.ErrnoException).code === "ENOENT") continue;
            throw missing;
          }
          directory(existing, true);
          requireValue(Date.now() - existing.mtimeMs < 30_000, "STALE_LOCK");
          requireValue(Date.now() < deadline, "BUSY");
          await delay(20, undefined, { signal });
        }
      }
      directory(lock, true);
      await this.checkRoot();
      cancelled(signal);
      return await work();
    } catch (error) {
      if (signal?.aborted) throw new ArtifactStoreError("CANCELLED");
      if (error instanceof ArtifactStoreError) throw error;
      throw new ArtifactStoreError("CORRUPT");
    } finally {
      if (lock) {
        try {
          await this.checkRoot();
          requireValue(sameFile(lock, await lstat(path)));
          await rmdir(path);
        } catch { throw new ArtifactStoreError("CORRUPT"); }
      }
    }
  }

  private describe(hash: string, manifest: Manifest, file: Subject): StoredArtifact {
    const artifactId = `${this.storeId}.${hash}.${file.fileId}`;
    return { artifactId, uri: `mcpval://artifacts/${artifactId}`, name: file.name, mimeType: file.mimeType,
      sizeBytes: file.sizeBytes, sha256: file.sha256, expiresAt: manifest.expiresAt, validationId: manifest.validationId };
  }

  private async load(hash: string, signal?: AbortSignal) {
    requireValue(hex64.test(hash));
    const path = join(this.options.root, hash);
    directory(await lstat(path), true);
    const bytes = await boundedRead(join(path, "manifest.json"), maximumManifestBytes, true, signal);
    requireValue(digest(bytes) === hash);
    const manifest = parseManifest(bytes);
    requireValue(manifest.storeId === this.storeId);
    requireValue(JSON.stringify(await names(path, 2)) === JSON.stringify([manifest.bundleName, "manifest.json"].sort()));
    const bundle = join(path, manifest.bundleName);
    directory(await lstat(bundle), true);
    requireValue(JSON.stringify(await names(bundle, maximumFiles)) === JSON.stringify(manifest.files.map(file => file.name).sort()));
    let size = bytes.length;
    for (const file of manifest.files) {
      const info = await lstat(join(bundle, file.name));
      regular(info, this.options.maximumArtifactBytes, true);
      requireValue(info.size === file.sizeBytes);
      size += info.size;
      requireValue(size <= this.options.maximumBytes, "QUOTA");
    }
    return { manifest, path, bundle, size };
  }

  private async removeBundle(hash: string, signal?: AbortSignal) {
    const loaded = await this.load(hash, signal);
    // Validate every byte before deleting even an expired bundle. Corrupt/unknown data is operator-owned.
    for (const file of loaded.manifest.files) {
      const bytes = await boundedRead(join(loaded.bundle, file.name), this.options.maximumArtifactBytes, true, signal);
      requireValue(digest(bytes) === file.sha256);
    }
    await this.checkRoot();
    for (const file of loaded.manifest.files) await unlink(join(loaded.bundle, file.name));
    await rmdir(loaded.bundle);
    await unlink(join(loaded.path, "manifest.json"));
    await rmdir(loaded.path);
  }

  private async inventory(signal?: AbortSignal) {
    let bytes = 0, bundles = 0;
    for (const name of await names(this.options.root, 10_004)) {
      cancelled(signal);
      if (name === ".store-id" || name === ".lock") continue;
      // A crash can leave a staging reservation. Never reclaim a potentially active writer.
      requireValue(!name.startsWith(".pending-"), "STALE_STAGING");
      requireValue(hex64.test(name));
      const loaded = await this.load(name, signal);
      if (Date.parse(loaded.manifest.expiresAt) <= Date.now()) await this.removeBundle(name, signal);
      else { bytes += loaded.size; bundles++; }
      requireValue(bytes <= this.options.maximumBytes && bundles <= this.options.maximumBundles, "QUOTA");
    }
    return { bytes, bundles };
  }

  async retain(outputDirectory: string, cliExitCode: number, signal?: AbortSignal): Promise<StoredArtifact[]> {
    return this.locked(async () => {
      requireValue(typeof outputDirectory === "string" && isAbsolute(outputDirectory) &&
        Number.isInteger(cliExitCode) && cliExitCode >= 0 && cliExitCode <= 255, "INVALID_INPUT");
      const inventory = await this.inventory(signal);
      requireValue(inventory.bundles < this.options.maximumBundles, "QUOTA");
      directory(await lstat(outputDirectory), false);
      requireValue(await realpath(outputDirectory) === outputDirectory, "INVALID_INPUT");
      const children = await names(outputDirectory, maximumFiles);
      const snapshots = new Map<string, { size: number; sha256: string }>();
      let sourceBytes = 0;
      for (const child of children) {
        const path = join(outputDirectory, child), info = await lstat(path);
        if (info.isDirectory()) {
          requireValue(child.startsWith("mcp-validation-") && safeName.test(child));
          directory(info, false);
          for (const name of await names(path, maximumFiles)) {
            requireValue(safeName.test(name));
            const subjectPath = join(path, name);
            const size = (await lstat(subjectPath)).size;
            sourceBytes += size;
            requireValue(sourceBytes + inventory.bytes <= this.options.maximumBytes, "QUOTA");
            const bytes = await boundedRead(subjectPath, this.options.maximumArtifactBytes, false, signal);
            snapshots.set(subjectPath, { size: bytes.length, sha256: digest(bytes) });
          }
        } else {
          regular(info, this.options.maximumArtifactBytes, false);
          sourceBytes += info.size;
          requireValue(sourceBytes + inventory.bytes <= this.options.maximumBytes, "QUOTA");
        }
      }
      cancelled(signal);
      const verified = await inspectCommittedArtifacts(outputDirectory, cliExitCode, false);
      cancelled(signal);
      requireValue(verified.exitCode === 0 &&
        ["published", "partial"].includes(verified.outputs["artifact-state"]), "INVALID_BUNDLE");
      const bundle = verified.outputs["artifact-directory"], bundleName = basename(bundle);
      requireValue(dirname(bundle) === outputDirectory && safeName.test(bundleName));
      const paths: unknown = JSON.parse(verified.outputs["artifact-paths"]);
      requireValue(Array.isArray(paths) && paths.length > 0 && paths.length <= maximumFiles);
      requireValue(new Set(paths).size === paths.length);
      const files = paths.map((path: unknown): Subject => {
        requireValue(typeof path === "string" && dirname(path) === bundle && snapshots.has(path));
        const snapshot = snapshots.get(path)!;
        const name = basename(path);
        return { fileId: nonce(), name, mimeType: mime(name), sizeBytes: snapshot.size, sha256: snapshot.sha256 };
      });
      const createdAt = new Date();
      const manifest: Manifest = { version: 1, storeId: this.storeId, bundleName,
        validationId: verified.outputs["validation-id"], createdAt: createdAt.toISOString(),
        expiresAt: new Date(createdAt.getTime() + this.options.retentionSeconds * 1000).toISOString(), files };
      const manifestBytes = Buffer.from(JSON.stringify(manifest));
      requireValue(manifestBytes.length <= maximumManifestBytes, "QUOTA");
      parseManifest(manifestBytes);
      const total = files.reduce((sum, file) => sum + file.sizeBytes, manifestBytes.length);
      requireValue(total + inventory.bytes <= this.options.maximumBytes, "QUOTA");
      const hash = digest(manifestBytes), staging = join(this.options.root, `.pending-${nonce()}`);
      const stagingBundle = join(staging, bundleName);
      const written: string[] = [];
      let published = false, bundleCreated = false, stageCreated = false;
      try {
        await mkdir(staging, { mode: 0o700 }); stageCreated = true;
        await mkdir(stagingBundle, { mode: 0o700 }); bundleCreated = true;
        for (const file of files) {
          const bytes = await boundedRead(join(bundle, file.name), this.options.maximumArtifactBytes, false, signal);
          requireValue(bytes.length === file.sizeBytes && digest(bytes) === file.sha256, "INVALID_BUNDLE");
          const destination = join(stagingBundle, file.name);
          written.push(destination);
          await privateWrite(destination, bytes);
        }
        cancelled(signal);
        const copied = await inspectCommittedArtifacts(staging, cliExitCode, false);
        cancelled(signal);
        requireValue(copied.exitCode === 0 && copied.outputs["artifact-state"] === verified.outputs["artifact-state"] &&
          copied.outputs["validation-id"] === manifest.validationId, "INVALID_BUNDLE");
        written.push(join(staging, "manifest.json"));
        await privateWrite(join(staging, "manifest.json"), manifestBytes);
        await syncDirectory(stagingBundle);
        await syncDirectory(staging);
        await this.checkRoot();
        cancelled(signal);
        requireValue(Date.parse(manifest.expiresAt) > Date.now(), "EXPIRED");
        await rename(staging, join(this.options.root, hash));
        published = true;
        await syncDirectory(this.options.root);
        return files.map(file => this.describe(hash, manifest, file));
      } finally {
        if (stageCreated && !published) {
          await this.checkRoot();
          // Remove only this operation's known files; unexpected entries make rmdir fail closed.
          for (const path of written) {
            try { regular(await lstat(path), Math.max(this.options.maximumArtifactBytes, maximumManifestBytes), true); await unlink(path); }
            catch (error) { if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error; }
          }
          if (bundleCreated) await rmdir(stagingBundle);
          await rmdir(staging);
        }
      }
    }, signal);
  }

  async read(artifactId: string, signal?: AbortSignal): Promise<{ artifact: StoredArtifact; bytes: Buffer }> {
    cancelled(signal);
    requireValue(typeof artifactId === "string" &&
      /^[a-f0-9]{32}\.[a-f0-9]{64}\.[a-f0-9]{32}$/.test(artifactId), "INVALID_ID");
    const [storeId, hash, fileId] = artifactId.split(".");
    requireValue(storeId === this.storeId, "FOREIGN_STORE");
    return this.locked(async () => {
      try { await lstat(join(this.options.root, hash)); } catch (error) {
        if ((error as NodeJS.ErrnoException).code === "ENOENT") fail("NOT_FOUND");
        throw error;
      }
      const loaded = await this.load(hash, signal);
      requireValue(Date.parse(loaded.manifest.expiresAt) > Date.now(), "EXPIRED");
      const file = loaded.manifest.files.find(subject => subject.fileId === fileId);
      requireValue(file, "NOT_FOUND");
      const bytes = await boundedRead(join(loaded.bundle, file.name), this.options.maximumArtifactBytes, true, signal);
      requireValue(bytes.length === file.sizeBytes && digest(bytes) === file.sha256);
      await this.checkRoot();
      cancelled(signal);
      requireValue(Date.parse(loaded.manifest.expiresAt) > Date.now(), "EXPIRED");
      return { artifact: this.describe(hash, loaded.manifest, file), bytes };
    }, signal);
  }
}
