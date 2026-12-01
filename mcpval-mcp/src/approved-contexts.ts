import { createHash } from "node:crypto";
import { constants, lstatSync, realpathSync, type Stats } from "node:fs";
import { lstat, mkdir, open, opendir, rmdir } from "node:fs/promises";
import { isAbsolute, join, relative, resolve, sep } from "node:path";
import { z } from "zod";
import { CredentialAliasSchema, normalizeCredentialTarget } from "./credential-aliases.js";
import { parseUniqueJson } from "./unique-json.js";
import { AccessIntentSchema, AssuranceProfileSchema } from "./validation-inputs.js";
import type { CliResult } from "./cli-runner.js";

export const ContextIdSchema = z.string().regex(/^[A-Za-z0-9_-]{16,64}$/)
  .describe("Opaque ID of a single-use operator-approved context. Requires explicit matching access; other assessment options come only from that context.");
export const maximumContextClaims = 1024;
const maximumMetadataBytes = 32 * 1024;
const maximumConfigurationBytes = 1024 * 1024;
const maximumPrerequisiteBytes = 16 * 1024 * 1024;
const fileReference = z.string().min(1).max(1024);
const metadataSchema = z.strictObject({
  schemaVersion: z.literal(1),
  target: z.string().max(2048),
  access: AccessIntentSchema.exclude(["unspecified"]),
  assurance: AssuranceProfileSchema,
  configurationFile: fileReference,
  validationId: z.string().regex(/^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$/),
  credentialAlias: CredentialAliasSchema.optional(),
  expiresAt: z.iso.datetime(),
  identityBaselineFile: fileReference.optional(),
  providerHarnessFile: fileReference.optional(),
  providerAuthorizationKeyFile: fileReference.optional(),
  conformanceResultsFile: fileReference.optional(),
  collectConformanceFile: fileReference.optional(),
}).refine(value => !(value.conformanceResultsFile && value.collectConformanceFile))
  .refine(value => value.access === "public" || value.credentialAlias !== undefined);

const prerequisiteOptions = [
  ["identityBaselineFile", "--identity-baseline"],
  ["providerHarnessFile", "--provider-harness"],
  ["providerAuthorizationKeyFile", "--provider-authorization-key"],
  ["conformanceResultsFile", "--conformance-results"],
  ["collectConformanceFile", "--collect-conformance"],
] as const;

export interface ContextDirectory {
  path: string;
  device: number;
  inode: number;
}

export class ContextAdmissionError extends Error {
  constructor(readonly code: string, message: string, readonly exitCode = 64) { super(message); }
}

function deny(code: string, message: string, exitCode = 64): never {
  throw new ContextAdmissionError(code, message, exitCode);
}

function owned(stat: Stats, directory: boolean): boolean {
  return process.platform === "win32" ||
    ((typeof process.getuid !== "function" || stat.uid === process.getuid()) &&
      (stat.mode & (directory ? 0o077 : 0o022)) === 0);
}

function inside(root: string, path: string): boolean {
  const suffix = relative(root, path);
  return suffix === "" || (!suffix.startsWith(`..${sep}`) && suffix !== ".." && !isAbsolute(suffix));
}

export function loadContextDirectory(value: string | undefined, workspace = process.cwd()): ContextDirectory | undefined {
  if (value === undefined) return undefined;
  try {
    if (!value || value.length > 4096 || !isAbsolute(value) || /[\u0000-\u001f\u007f]/.test(value)) throw new Error();
    const path = resolve(value);
    const stat = lstatSync(path);
    const workspacePath = realpathSync(workspace);
    if (!stat.isDirectory() || stat.isSymbolicLink() || !owned(stat, true) || realpathSync(path) !== path ||
        inside(workspacePath, path) || inside(path, workspacePath)) throw new Error();
    return Object.freeze({ path, device: stat.dev, inode: stat.ino });
  } catch {
    throw new Error("MCPVAL_CONTEXT_DIRECTORY must be an existing private, nonsymlink directory outside the wrapper working directory.");
  }
}

async function checkDirectory(directory: ContextDirectory): Promise<void> {
  const stat = await lstat(directory.path);
  if (!stat.isDirectory() || stat.isSymbolicLink() || !owned(stat, true) ||
      stat.dev !== directory.device || stat.ino !== directory.inode || realpathSync(directory.path) !== directory.path)
    throw new Error("Context directory changed.");
}

function referencePath(directory: ContextDirectory, name: string): string {
  if (isAbsolute(name) || /[\\\u0000-\u001f\u007f]/.test(name) || name.split("/").some(part => !part || part === "." || part === ".."))
    throw new Error("Invalid context file reference.");
  const path = resolve(directory.path, name);
  if (!inside(directory.path, path) || path === directory.path) throw new Error("Invalid context file reference.");
  return path;
}

interface CheckedFile {
  path: string;
  maximumBytes: number;
  digest: string;
  content?: string;
}

async function inspectFile(directory: ContextDirectory, path: string, maximumBytes: number, retain = false): Promise<CheckedFile> {
  await checkDirectory(directory);
  const parts = relative(directory.path, path).split(sep);
  for (let index = 1; index < parts.length; index++) {
    const stat = await lstat(join(directory.path, ...parts.slice(0, index)));
    if (!stat.isDirectory() || stat.isSymbolicLink() || !owned(stat, true)) throw new Error("Invalid context file parent.");
  }
  const before = await lstat(path);
  if (!before.isFile() || before.isSymbolicLink() || !owned(before, false) || before.size > maximumBytes)
    throw new Error("Invalid context file.");
  const handle = await open(path, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
  try {
    const stat = await handle.stat();
    if (!stat.isFile() || stat.dev !== before.dev || stat.ino !== before.ino || !owned(stat, false) || stat.size > maximumBytes)
      throw new Error("Context file changed.");
    const hash = createHash("sha256");
    const chunks: Buffer[] = [];
    const buffer = Buffer.alloc(Math.min(64 * 1024, maximumBytes + 1));
    let total = 0;
    for (;;) {
      const { bytesRead } = await handle.read(buffer, 0, Math.min(buffer.length, maximumBytes + 1 - total), null);
      if (bytesRead === 0) break;
      total += bytesRead;
      if (total > maximumBytes) throw new Error("Context file too large.");
      hash.update(buffer.subarray(0, bytesRead));
      if (retain) chunks.push(Buffer.from(buffer.subarray(0, bytesRead)));
    }
    const after = await handle.stat();
    if (after.size !== stat.size || after.mtimeMs !== stat.mtimeMs || after.ctimeMs !== stat.ctimeMs)
      throw new Error("Context file changed.");
    return { path, maximumBytes, digest: hash.digest("hex"), content: retain ? new TextDecoder("utf-8", { fatal: true }).decode(Buffer.concat(chunks)) : undefined };
  } finally { await handle.close(); }
}

function checkTime(expiry: number, signal?: AbortSignal): void {
  if (signal?.aborted) deny("CONTEXT_CANCELLED", "Approved context invocation was cancelled before launch.", 124);
  if (Date.now() >= expiry) deny("CONTEXT_EXPIRED", "The approved context has expired.");
}

async function reserveValidationId(directory: ContextDirectory, validationId: string, expiry: number, signal?: AbortSignal): Promise<void> {
  await checkDirectory(directory);
  const claims = join(directory.path, ".claims");
  try { await mkdir(claims, { mode: 0o700 }); }
  catch (error) { if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error; }
  const stat = await lstat(claims);
  if (!stat.isDirectory() || stat.isSymbolicLink() || !owned(stat, true)) throw new Error("Invalid claims directory.");
  const lock = join(claims, ".lock");
  try { await mkdir(lock, { mode: 0o700 }); }
  catch (error) {
    if ((error as NodeJS.ErrnoException).code === "EEXIST")
      deny("CONTEXT_ADMISSION_BUSY", "Context admission is busy or requires operator recovery; retry only after the active admission completes.", 75);
    throw error;
  }
  try {
    checkTime(expiry, signal);
    const claimName = `${createHash("sha256").update(validationId).digest("hex")}.claim`;
    const claimPath = join(claims, claimName);
    try {
      await lstat(claimPath);
      deny("CONTEXT_REPLAY", "This reserved validation ID has already been consumed.");
    } catch (error) { if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error; }
    let count = 0;
    const entries = await opendir(claims);
    for await (const entry of entries) {
      if (entry.name === ".lock") continue;
      if (!/^[a-f0-9]{64}\.claim$/.test(entry.name) || !entry.isFile() || entry.isSymbolicLink())
        throw new Error("Invalid claim entry.");
      const entryStat = await lstat(join(claims, entry.name));
      if (!entryStat.isFile() || entryStat.size > 8 || !owned(entryStat, false)) throw new Error("Invalid claim entry.");
      if (++count >= maximumContextClaims)
        deny("CONTEXT_CLAIMS_EXHAUSTED", "The bounded context claim ledger is full; operator intervention is required.");
    }
    checkTime(expiry, signal);
    const claim = await open(claimPath, constants.O_WRONLY | constants.O_CREAT | constants.O_EXCL | (constants.O_NOFOLLOW ?? 0), 0o600);
    try { await claim.writeFile("claimed\n"); await claim.sync(); }
    finally { await claim.close(); }
    if (process.platform !== "win32") {
      const handle = await open(claims, constants.O_RDONLY);
      try { await handle.sync(); } finally { await handle.close(); }
    }
  } finally { await rmdir(lock); }
}

export async function prepareApprovedContext(
  input: { server: string; contextId?: string; access?: string; assurance?: string; [key: string]: unknown },
  directory: ContextDirectory | undefined,
  signal?: AbortSignal,
) {
  try {
    if (!directory) deny("CONTEXTS_DISABLED", "Operator-approved contexts are not configured.");
    if (signal?.aborted) deny("CONTEXT_CANCELLED", "Approved context invocation was cancelled before launch.", 124);
    ContextIdSchema.parse(input.contextId);
    if (Object.entries(input).some(([key, value]) => value !== undefined && !["server", "access", "assurance", "contextId"].includes(key)))
      deny("CONTEXT_OVERRIDE_FORBIDDEN", "Context calls accept only server, explicit access, contextId, and an optional matching assurance.");
    const metadataFile = await inspectFile(directory, referencePath(directory, `${input.contextId}.json`), maximumMetadataBytes, true);
    const metadata = metadataSchema.parse(parseUniqueJson(metadataFile.content!, 1));
    const target = normalizeCredentialTarget(metadata.target);
    if (!target || normalizeCredentialTarget(input.server) !== target)
      deny("CONTEXT_TARGET_MISMATCH", "The approved context does not authorize this exact HTTPS endpoint.");
    if (input.access === undefined || input.access !== metadata.access)
      deny("CONTEXT_ACCESS_MISMATCH", "Explicit access must exactly match the approved context.");
    if (input.assurance !== undefined && input.assurance !== metadata.assurance)
      deny("CONTEXT_ASSURANCE_MISMATCH", "Requested assurance must exactly match the approved context.");
    const expiry = Date.parse(metadata.expiresAt);
    checkTime(expiry, signal);
    const files = [metadataFile];
    const configuration = await inspectFile(directory, referencePath(directory, metadata.configurationFile),
      maximumConfigurationBytes, metadata.assurance === "native");
    if (metadata.assurance === "native") {
      const document = z.record(z.string(), z.unknown()).parse(parseUniqueJson(configuration.content!, 64, true));
      const executionEntries = Object.entries(document).filter(([key]) => key.toLowerCase() === "execution");
      const execution = executionEntries.length === 1
        ? z.record(z.string(), z.unknown()).parse(executionEntries[0][1]) : {};
      const modes = Object.entries(execution).filter(([key]) => key.toLowerCase() === "mode");
      const mode = modes.length === 1 ? modes[0][1] : undefined;
      if (!(typeof mode === "string" && ["standard", "elevated"].includes(mode.trim().toLowerCase()) ||
            mode === 1 || mode === 2))
        deny("NATIVE_STANDARD_ADMISSION_REQUIRED", "Native assessment requires an explicitly admitted Standard or Elevated mode in the operator-owned configuration.");
    }
    files.push(configuration);
    const args = ["--server", target, "--access", metadata.access, "--assurance", metadata.assurance, "--validation-id", metadata.validationId];
    for (const [property, option] of prerequisiteOptions) {
      const name = metadata[property];
      if (name === undefined) continue;
      const file = await inspectFile(directory, referencePath(directory, name), maximumPrerequisiteBytes);
      files.push(file);
      args.push(option, file.path);
    }
    if (metadata.assurance === "provider") args.push("--sign-attestation");
    return {
      configurationFile: configuration.path,
      args,
      deadline: expiry,
      credentialInput: { server: target, credentialAlias: metadata.credentialAlias },
      beforeLaunch: async (): Promise<CliResult | undefined> => {
        try {
          checkTime(expiry, signal);
          for (const file of files) {
            if ((await inspectFile(directory, file.path, file.maximumBytes)).digest !== file.digest)
              deny("CONTEXT_CHANGED", "Approved context inputs changed before launch.");
          }
          await reserveValidationId(directory, metadata.validationId, expiry, signal);
          checkTime(expiry, signal);
          return undefined;
        } catch (error) { return contextFailure(error); }
      },
    };
  } catch (error) {
    if (error instanceof ContextAdmissionError) throw error;
    deny("CONTEXT_INVALID", "The approved context or its referenced files are invalid or unavailable.");
  }
}

export function contextFailure(error: unknown): CliResult {
  return error instanceof ContextAdmissionError
    ? { exitCode: error.exitCode, stdout: "", stderr: error.message, errorCode: error.code }
    : { exitCode: 64, stdout: "", stderr: "Approved context admission could not be established.", errorCode: "CONTEXT_ADMISSION_FAILED" };
}
