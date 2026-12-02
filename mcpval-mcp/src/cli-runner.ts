/**
 * CLI runner — executes the mcpval CLI and captures structured output.
 * Single responsibility: spawn process, capture stdout/stderr, parse results.
 */
import { spawn, type ChildProcess } from "node:child_process";
import { accessSync, constants, realpathSync, statSync } from "node:fs";
import { mkdtemp, open, readdir, realpath, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, join, resolve } from "node:path";
import { config } from "./config.js";
import { ArtifactStoreError } from "./artifact-store.js";
import { startWindowsSupervisedCli, windowsSupervisorLimits } from "./windows-supervisor.js";
import { parseUniqueJson } from "./unique-json.js";
import { z } from "zod";

export const cliContracts = {
  commandManifest: { documentType: "mcpval.command-manifest", supportedSchemaMajors: [1] },
  validationResult: { documentType: "mcpval.assurance-result", supportedSchemaMajors: [2, 3] },
} as const;

function compatibleSchemaVersion(value: unknown, majors: readonly number[]): boolean {
  if (typeof value !== "string") return false;
  const parts = value.split(".");
  return parts.length === 3 && majors.includes(Number(parts[0])) && parts.every(part =>
    part.length <= 10 && /^(0|[1-9][0-9]*)$/.test(part) && Number(part) <= 2147483647);
}

const manifestOption = z.object({
  name: z.string().regex(/^--?[a-zA-Z0-9][a-zA-Z0-9-]*$/),
  aliases: z.array(z.string().regex(/^(?:--?|\/)[a-zA-Z0-9?][a-zA-Z0-9?-]*$/)),
  arity: z.object({ minimum: z.number().int().nonnegative(), maximum: z.number().int().nonnegative() })
    .refine(value => value.minimum <= value.maximum && value.maximum <= 2147483647),
});
const commandManifest = z.object({
  documentType: z.literal(cliContracts.commandManifest.documentType),
  documentSchemaVersion: z.string().refine(value =>
    compatibleSchemaVersion(value, cliContracts.commandManifest.supportedSchemaMajors)),
  rootOptions: z.array(manifestOption),
  commands: z.array(z.object({ name: z.string().min(1), options: z.array(manifestOption) })),
  assuranceProfiles: z.array(z.object({
    profileId: z.string().min(1), revision: z.string().min(1),
    minimumExecutionMode: z.enum(["safe", "standard", "elevated"]),
  })).optional(),
});

function supportsInvocation(raw: string, invocation: CliInvocation): boolean {
  const manifest = commandManifest.parse(parseUniqueJson(raw, 16, true));
  const commandNames = new Set<string>();
  const optionsByCommand = new Map<string, Map<string, z.infer<typeof manifestOption>>>();
  for (const command of [{ name: "", options: manifest.rootOptions }, ...manifest.commands]) {
    if (commandNames.has(command.name)) throw new Error("Duplicate command.");
    commandNames.add(command.name);
    const options = new Map<string, z.infer<typeof manifestOption>>();
    for (const option of command.options) {
      for (const name of [option.name, ...option.aliases]) {
        if (options.has(name)) throw new Error("Duplicate option.");
        options.set(name, option);
      }
    }
    optionsByCommand.set(command.name, options);
  }
  const options = optionsByCommand.get(invocation.command);
  if (!options ||
      ((invocation.configFile !== undefined || invocation.configJson !== undefined) && !options.has("--config")) ||
      (invocation.captureResultJson && !options.has("--output"))) return false;
  const args = invocation.args ?? [];
  const assurance = args.find(token => token.startsWith("--assurance="))?.slice("--assurance=".length) ??
    (args.indexOf("--assurance") >= 0 ? args[args.indexOf("--assurance") + 1] : undefined);
  if (assurance === "native") {
    const profiles = manifest.assuranceProfiles?.filter(profile => profile.profileId === assurance);
    if (profiles?.length !== 1 || profiles[0].revision !== "1.0.0" ||
        profiles[0].minimumExecutionMode !== "standard") return false;
  }
  for (let index = 0; index < args.length; index++) {
    const token = args[index];
    const option = options.get(token.split("=", 1)[0]);
    if (!option) return false;
    if (token.includes("=")) continue;
    index += option.arity.minimum;
    for (let count = option.arity.minimum; count < option.arity.maximum &&
        index + 1 < args.length && !args[index + 1].startsWith("-"); count++) index++;
  }
  return true;
}

const activeExecutions = new Set<{ cancel: () => void; settled: Promise<CliResult>; cleanup: { failed: boolean } }>();
const activeInvocations = new Set<Promise<CliResult>>();
const unresolvedArtifactRoots = new Set<string>();
let shuttingDown = false;
let cleanupDegraded = false;
let runningOperations = 0;
const operationQueue: { launch: () => void; cancel: () => void }[] = [];

function scheduleCliOperation(operation: () => Promise<CliResult>, signal?: AbortSignal): Promise<CliResult> {
  const cancelled = (): CliResult => ({ exitCode: 124, stdout: "", stderr: "CLI operation cancelled before launch." });
  if (shuttingDown || signal?.aborted) return Promise.resolve(cancelled());
  if (runningOperations >= config.maximumConcurrentCliOperations &&
      operationQueue.length >= config.maximumQueuedCliOperations)
    return Promise.resolve({ exitCode: 75, stdout: "", stderr: "CLI operation queue is full; retry later." });
  const pending = new Promise<CliResult>((accept, reject) => {
    const detach = () => signal?.removeEventListener("abort", queued.cancel);
    const queued = {
      cancel: () => {
        const index = operationQueue.indexOf(queued);
        if (index < 0) return;
        operationQueue.splice(index, 1);
        detach();
        accept(cancelled());
      },
      launch: () => {
        detach();
        if (shuttingDown || signal?.aborted) { accept(cancelled()); return; }
        runningOperations++;
        void (async () => {
          try { accept(await operation()); }
          catch (error) { reject(error); }
          finally {
            runningOperations--;
            operationQueue.shift()?.launch();
          }
        })();
      },
    };
    if (runningOperations < config.maximumConcurrentCliOperations) queued.launch();
    else {
      operationQueue.push(queued);
      signal?.addEventListener("abort", queued.cancel, { once: true });
      if (signal?.aborted) queued.cancel();
    }
  });
  activeInvocations.add(pending);
  return pending.finally(() => activeInvocations.delete(pending));
}

export async function shutdownCliProcesses(): Promise<void> {
  shuttingDown = true;
  for (const queued of [...operationQueue]) queued.cancel();
  const executions = [...activeExecutions];
  for (const execution of executions) execution.cancel();
  const outcomes = await Promise.allSettled([...executions.map(execution => execution.settled), ...activeInvocations]);
  if (executions.some(execution => execution.cleanup.failed) || outcomes.some(outcome => outcome.status === "rejected") || unresolvedArtifactRoots.size > 0)
    throw new Error("Owned CLI process or artifact cleanup failed after all cleanup tasks drained.");
}

export interface CliResult {
  exitCode: number;
  stdout: string;
  stderr: string;
  /** Parsed JSON result from the output directory, if available */
  resultJson?: Record<string, unknown>;
  processCleanupConfirmed?: boolean;
  /** Absolute executable selected for this availability probe. */
  cliPath?: string;
  errorCode?: string;
  artifacts?: import("./artifact-store.js").StoredArtifact[];
  artifactError?: { code: string; message: string };
  resultError?: { code: string; message: string };
}

export interface CliInvocation {
  command: "validate" | "health-check" | "discover";
  args?: string[];
  configJson?: Record<string, unknown>;
  /** Original operator-owned private configuration; never copied into temporary config JSON. */
  configFile?: string;
  beforeLaunch?: () => Promise<CliResult | undefined>;
  /** Operator approval expiry, also bounding the worker's remaining runtime. */
  deadline?: number;
  captureResultJson?: boolean;
  signal?: AbortSignal;
  /** Reuse the executable checked by the handler's availability probe. */
  cliPath?: string;
}

async function terminateOwnedTree(child: ChildProcess, abandoned: () => boolean): Promise<void> {
  if (!child.pid) return;
  const signalGroup = (signal: NodeJS.Signals | 0): boolean => {
    try { process.kill(-child.pid!, signal); return true; }
    catch (error) {
      if ((error as NodeJS.ErrnoException).code === "ESRCH") return false;
      throw error;
    }
  };
  if (!signalGroup("SIGTERM")) return;
  await new Promise<void>(resolve => setTimeout(resolve, config.processTerminationGraceMs));
  signalGroup("SIGKILL");
  while (signalGroup(0)) {
    if (abandoned()) throw new Error("Owned process-group exit remains unconfirmed.");
    await new Promise<void>(resolve => setTimeout(resolve, config.processExitPollMs));
  }
}

async function executeOwnedCli(file: string, args: string[], environment: NodeJS.ProcessEnv, signal?: AbortSignal, timeoutMs: number = config.defaultTimeoutMs, deadline?: number): Promise<CliResult> {
  if (cleanupDegraded) return { exitCode: 70, stdout: "", stderr: "Owned CLI cleanup is unconfirmed; new launches are blocked.", processCleanupConfirmed: false };
  if (shuttingDown || signal?.aborted) return { exitCode: 124, stdout: "", stderr: "CLI operation cancelled before launch." };
  if (deadline !== undefined) {
    const remaining = deadline - Date.now();
    if (!Number.isFinite(remaining) || remaining <= 0)
      return { exitCode: 64, stdout: "", stderr: "The approved context expired before worker launch.", errorCode: "CONTEXT_EXPIRED" };
    timeoutMs = Math.min(timeoutMs, remaining);
  }
  if (process.platform === "win32") {
    if (timeoutMs > windowsSupervisorLimits.maximumRunMs)
      return { exitCode: 64, stdout: "", stderr: "Configured CLI timeout exceeds the Windows supervisor v1 execution limit; no worker was launched." };
    const execution = startWindowsSupervisedCli(file, args, environment, signal, timeoutMs,
      Math.min(config.maximumCliOutputBytes, windowsSupervisorLimits.maximumOutputBytes));
    activeExecutions.add(execution);
    try { return await execution.settled; }
    finally {
      if (execution.cleanup.failed) cleanupDegraded = true;
      else activeExecutions.delete(execution);
    }
  }
  const child = spawn(file, args, {
    env: environment, windowsHide: true, detached: true, stdio: ["ignore", "pipe", "pipe"],
  });
  const stdout: Buffer[] = [];
  const stderr: Buffer[] = [];
  let retainedBytes = 0;
  let termination: Promise<void> | undefined;
  let forcedExit: number | undefined;
  let failure: string | undefined;
  const cleanup = { failed: false };
  let finished = false;
  let cleanupDeadline: ReturnType<typeof setTimeout> | undefined;
  let finish: (code: number | null) => void = () => {};
  const unconfirmed = () => {
    if (finished) return;
    cleanup.failed = true;
    cleanupDegraded = true;
    forcedExit = 70;
    failure = "CLI process-tree termination could not be confirmed; operation artifacts are retained.";
    child.stdout?.destroy();
    child.stderr?.destroy();
    child.unref();
    finish(null);
  };
  const stop = (exitCode?: number) => {
    if (exitCode !== undefined) forcedExit ??= exitCode;
    if (!finished && !cleanupDeadline) cleanupDeadline = setTimeout(unconfirmed, config.processCleanupTimeoutMs);
    termination ??= terminateOwnedTree(child, () => cleanup.failed).catch(unconfirmed);
  };
  const collect = (target: Buffer[], chunk: Buffer) => {
    const remaining = Math.max(0, config.maximumCliOutputBytes - retainedBytes);
    if (remaining > 0) target.push(Buffer.from(chunk.subarray(0, remaining)));
    retainedBytes += Math.min(remaining, chunk.length);
    if (chunk.length > remaining) { failure = "CLI output exceeded the configured byte limit."; stop(70); }
  };
  child.stdout!.on("data", (chunk: Buffer) => collect(stdout, chunk));
  child.stderr!.on("data", (chunk: Buffer) => collect(stderr, chunk));
  const streamFailure = () => { failure = "CLI output stream failed."; stop(70); };
  child.stdout!.on("error", streamFailure);
  child.stderr!.on("error", streamFailure);
  const onAbort = () => stop(124);
  signal?.addEventListener("abort", onAbort, { once: true });
  if (signal?.aborted) onAbort();
  const timeout = setTimeout(() => stop(124), timeoutMs);
  child.once("exit", () => stop());
  const settled = new Promise<CliResult>(resolve => {
    child.once("error", () => { failure = "CLI process could not be started or controlled."; forcedExit = 70; });
    finish = code => {
      if (finished) return;
      finished = true;
      clearTimeout(timeout);
      if (cleanupDeadline) clearTimeout(cleanupDeadline);
      signal?.removeEventListener("abort", onAbort);
      resolve({
        exitCode: forcedExit ?? code ?? 70,
        stdout: Buffer.concat(stdout).toString("utf8"),
        stderr: failure ?? Buffer.concat(stderr).toString("utf8"),
        processCleanupConfirmed: !cleanup.failed,
      });
    };
    child.once("close", async code => {
      stop();
      await termination;
      finish(code);
    });
  });
  const execution = { cancel: () => stop(124), settled, cleanup };
  activeExecutions.add(execution);
  try { return await settled; }
  finally { if (!cleanup.failed) activeExecutions.delete(execution); }
}

function buildCliEnvironment(command?: CliInvocation["command"], extraEnv?: Record<string, string>): NodeJS.ProcessEnv {
  const normalize = (name: string) => process.platform === "win32" ? name.toUpperCase() : name;
  const allowed = new Set<string>([
    ...config.cliEnvironment.runtime,
    ...(command ? config.cliEnvironment.assessment : []),
    ...(command === "validate" ? config.cliEnvironment.signing : []),
  ].map(normalize));
  const environment: NodeJS.ProcessEnv = {};
  for (const source of [process.env, extraEnv ?? {}]) {
    for (const [name, value] of Object.entries(source)) {
      const key = normalize(name);
      if (value !== undefined && allowed.has(key)) environment[key] = value;
    }
  }
  return environment;
}

/**
 * Resolves the path to the mcpval CLI executable.
 * Priority: MCPVAL_CLI_PATH env var → known dotnet tool paths → PATH lookup.
 */
export function resolveCliPath(): string {
  const envPath = process.env[config.cliPathEnvVar];
  const executable = (path: string): string | undefined => {
    try {
      if (!path || !statSync(path).isFile()) return undefined;
      accessSync(path, process.platform === "win32" ? constants.F_OK : constants.X_OK);
      return realpathSync(resolve(path));
    } catch { return undefined; }
  };
  if (envPath !== undefined) {
    const path = executable(envPath);
    if (!path) throw new Error("MCPVAL_CLI_PATH must select an existing executable file; fallback is disabled.");
    return path;
  }

  // 2. Check known dotnet global tool install locations
  const home = process.env.HOME || process.env.USERPROFILE || "";
  if (home) {
    const knownPaths = [
      join(home, ".dotnet", "tools", "mcpval"),              // macOS / Linux
      join(home, ".dotnet", "tools", "mcpval.exe"),          // Windows
    ];
    for (const p of knownPaths) {
      const path = executable(p);
      if (path) return path;
    }
  }

  const command = process.platform === "win32" ? `${config.cliCommand}.exe` : config.cliCommand;
  for (const directory of (process.env.PATH ?? "").split(delimiter)) {
    const path = executable(join(directory, command));
    if (path) return path;
  }
  throw new Error("CLI executable could not be resolved.");
}

/**
 * Checks if the mcpval CLI is available.
 */
export function getCliAvailability(signal?: AbortSignal): Promise<CliResult> {
  return scheduleCliOperation(async () => {
    try {
      const cliPath = resolveCliPath();
      return { ...await executeOwnedCli(cliPath, ["--version"], buildCliEnvironment(), signal, config.cliVersionTimeoutMs), cliPath };
    } catch {
      return { exitCode: 70, stdout: "", stderr: process.env[config.cliPathEnvVar] !== undefined
        ? "MCPVAL_CLI_PATH is invalid or unavailable; fallback is disabled."
        : "CLI availability could not be established." };
    }
  }, signal);
}

export async function isCliAvailable(signal?: AbortSignal): Promise<boolean> {
  return (await getCliAvailability(signal)).exitCode === 0;
}

/**
 * Gets the installed CLI version.
 */
export async function getCliVersion(): Promise<string> {
  const result = await getCliAvailability();
  return result.exitCode === 0 ? result.stdout.trim() : "not installed";
}

/**
 * Runs mcpval with the given command payload and returns structured results.
 * @param invocation Command-specific invocation payload
 * @param extraEnv Additional environment variables
 */
export function runCli(invocation: CliInvocation, extraEnv?: Record<string, string>): Promise<CliResult> {
  return scheduleCliOperation(() => runCliInvocation(invocation, extraEnv), invocation.signal);
}

async function runCliInvocation(invocation: CliInvocation, extraEnv?: Record<string, string>): Promise<CliResult> {
  if (cleanupDegraded) return { exitCode: 70, stdout: "", stderr: "Owned CLI cleanup is unconfirmed; new launches are blocked.", processCleanupConfirmed: false };
  if (invocation.configFile !== undefined && invocation.configJson !== undefined)
    return { exitCode: 64, stdout: "", stderr: "Only one CLI configuration source may be supplied." };
  const cliPath = invocation.cliPath ?? resolveCliPath();
  const probe = await executeOwnedCli(cliPath, ["config-schema", "--commands"], buildCliEnvironment(),
    invocation.signal, config.cliVersionTimeoutMs, invocation.deadline);
  if (probe.exitCode !== 0) return {
    ...probe, stdout: "", stderr: "CLI command capability probing failed; no target command was launched.",
    exitCode: probe.exitCode === 124 ? 124 : probe.exitCode === 64 ? 64 : 70,
    errorCode: probe.errorCode ?? (probe.exitCode === 124 ? "CLI_CANCELLED_OR_TIMED_OUT" : "CLI_CAPABILITIES_UNAVAILABLE"),
  };
  try {
    if (!supportsInvocation(probe.stdout, invocation)) return {
      exitCode: 70, stdout: "", errorCode: "CLI_CAPABILITIES_MISSING",
      stderr: "The selected CLI lacks a required command or option. Upgrade the CLI and wrapper together; no target command was launched.",
    };
  } catch {
    return { exitCode: 70, stdout: "", errorCode: "CLI_CAPABILITIES_INVALID",
      stderr: "The selected CLI returned an invalid or incompatible command manifest; no target command was launched." };
  }
  if (shuttingDown || invocation.signal?.aborted)
    return { exitCode: 124, stdout: "", stderr: "CLI operation cancelled before launch." };
  const tempRoot = await realpath(await mkdtemp(join(tmpdir(), "mcpval-mcp-")));
  const outputDir = join(tempRoot, "artifacts");
  const configPath = invocation.configFile ?? (invocation.configJson ? join(tempRoot, "config.json") : undefined);

  const fullArgs = [invocation.command, ...(invocation.args ?? [])];
  let preserveArtifacts = false;

  try {
    if (configPath && invocation.configJson) {
      await writeFile(configPath, `${JSON.stringify(invocation.configJson, null, 2)}\n`, { encoding: "utf-8", mode: 0o600 });
    }
    if (configPath) fullArgs.push("--config", configPath);
    if (invocation.captureResultJson) fullArgs.push("--output", outputDir);
    const admissionFailure = await invocation.beforeLaunch?.();
    if (admissionFailure) return admissionFailure;
    const execution = await executeOwnedCli(cliPath, fullArgs, buildCliEnvironment(invocation.command, extraEnv), invocation.signal,
      config.defaultTimeoutMs, invocation.deadline);

    preserveArtifacts = execution.processCleanupConfirmed === false;
    const loaded = invocation.captureResultJson && !preserveArtifacts ? await loadResultJson(outputDir) : undefined;
    if (loaded && "error" in loaded) {
      return {
        ...execution, exitCode: execution.exitCode === 0 ? 70 : execution.exitCode,
        resultError: loaded.error,
      };
    }
    const resultJson = loaded?.result;

    if (config.artifactStore && resultJson && !preserveArtifacts) {
      try {
        const storageDeadline = AbortSignal.timeout(config.artifactOperationTimeoutMs);
        const storageSignal = invocation.signal ? AbortSignal.any([invocation.signal, storageDeadline]) : storageDeadline;
        const artifacts = await config.artifactStore.retain(outputDir, execution.exitCode, storageSignal);
        return { ...execution, resultJson, artifacts };
      } catch (error) {
        if (!(error instanceof ArtifactStoreError)) throw error;
        console.error("Committed validation artifacts could not be retained.");
        return {
          ...execution, exitCode: 70, resultJson,
          artifactError: { code: error.code, message: error.message },
        };
      }
    }
    return { ...execution, resultJson };
  } catch {
    const loaded = invocation.captureResultJson ? await loadResultJson(outputDir) : undefined;

    console.error("mcpval CLI invocation failed before completion.");
    return {
      exitCode: 70,
      stdout: "",
      stderr: "CLI invocation failed before completion.",
      ...(loaded && "error" in loaded
        ? { resultError: loaded.error }
        : { resultJson: loaded?.result }),
    };
  } finally {
    if (!preserveArtifacts) {
      try { await rm(tempRoot, { recursive: true, force: true }); }
      catch {
        unresolvedArtifactRoots.add(tempRoot);
        cleanupDegraded = true;
        throw new Error("Owned CLI artifact cleanup failed; artifacts are retained and further launches are blocked.");
      }
    }
  }
}

export function normalizeCliExitCode(error: { code?: unknown; killed?: boolean }): number {
  if (error.killed) return 124;
  return typeof error.code === "number" && Number.isInteger(error.code)
    ? error.code
    : 70;
}

type ResultArtifactRead =
  | { result: Record<string, unknown> }
  | { error: { code: string; message: string } };

function rejectedResult(code: string, reason: string): ResultArtifactRead {
  return { error: { code, message: `${reason} No durable report references were issued. Execution may already have occurred; do not automatically retry effectful operations. Run the CLI directly with --output only for separately approved execution; temporary wrapper artifacts are cleaned up.` } };
}

async function loadResultJson(dir: string): Promise<ResultArtifactRead> {
  try {
    const entries = await readdir(dir, { withFileTypes: true });
    const resultFiles = entries
      .filter(entry => entry.isFile() && !entry.name.startsWith(".") && entry.name.endsWith("-result.json"))
      .map(entry => join(dir, entry.name));
    for (const entry of entries) {
      if (!entry.isDirectory() || !entry.name.startsWith("mcp-validation-")) continue;
      const bundle = join(dir, entry.name);
      const files = await readdir(bundle, { withFileTypes: true });
      resultFiles.push(...files
        .filter(file => file.isFile() && !file.name.startsWith(".") && file.name.endsWith("-result.json"))
        .map(file => join(bundle, file.name)));
    }
    if (resultFiles.length === 0)
      return rejectedResult("CLI_RESULT_MISSING", "CLI did not produce a committed canonical result.");
    if (resultFiles.length !== 1)
      return rejectedResult("CLI_RESULT_AMBIGUOUS", "CLI produced multiple canonical results; none was selected.");

    const file = await open(resultFiles[0], "r");
    try {
      const buffer = Buffer.alloc(config.maximumCliOutputBytes + 1);
      let length = 0;
      while (length < buffer.length) {
        const { bytesRead } = await file.read(buffer, length, buffer.length - length, null);
        if (bytesRead === 0) break;
        length += bytesRead;
      }
      if (length > config.maximumCliOutputBytes)
        return rejectedResult("CLI_RESULT_TOO_LARGE",
          `Canonical result exceeds the wrapper's ${config.maximumCliOutputBytes}-byte limit. The operator may adjust MCPVAL_MAX_CLI_OUTPUT_BYTES within its supported bound.`);
      let result: unknown;
      try {
        const content = new TextDecoder("utf-8", { fatal: true }).decode(buffer.subarray(0, length));
        result = parseUniqueJson(content, 64, true);
      } catch {
        return rejectedResult("CLI_RESULT_INVALID_JSON", "Canonical result has invalid UTF-8/JSON, duplicate properties or excessive nesting.");
      }
      if (result === null || typeof result !== "object" || Array.isArray(result))
        return rejectedResult("CLI_RESULT_INVALID_SHAPE", "Canonical result must be a JSON object.");
      const artifact = result as Record<string, unknown>;
      if (artifact.documentType !== cliContracts.validationResult.documentType ||
          !compatibleSchemaVersion(artifact.documentSchemaVersion, cliContracts.validationResult.supportedSchemaMajors))
        return rejectedResult("CLI_RESULT_UNSUPPORTED", "Canonical result document type or schema version is unsupported. Upgrade the CLI and wrapper together.");
      if (artifact.assurance === null || typeof artifact.assurance !== "object" || Array.isArray(artifact.assurance))
        return rejectedResult("CLI_RESULT_INVALID_SHAPE", "Canonical result is missing its assurance object.");
      return { result: artifact };
    } finally {
      await file.close();
    }
  } catch (error) {
    if (error !== null && typeof error === "object" && "code" in error && error.code === "ENOENT")
      return rejectedResult("CLI_RESULT_MISSING", "CLI did not produce a readable committed canonical result.");
    return rejectedResult("CLI_RESULT_UNREADABLE", "Canonical result could not be read.");
  }
}

