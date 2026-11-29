import { readFileSync } from "fs";
import { parseCredentialAliases } from "./credential-aliases.js";
import { loadContextDirectory } from "./approved-contexts.js";
import { ArtifactStore } from "./artifact-store.js";

/**
 * Configuration for the mcpval MCP server.
 * All settings are centralized here — no hardcoded values in tool handlers.
 */
const packageVersion = (() => {
  try {
    const packageJson = JSON.parse(readFileSync(new URL("../package.json", import.meta.url), "utf-8")) as {
      version?: string;
    };

    return packageJson.version ?? "0.0.0";
  } catch {
    return "0.0.0";
  }
})();

const localExecutionEnvironmentVariable = "MCPVAL_ENABLE_LOCAL_EXECUTION";
const localExecutionEnabled = process.env[localExecutionEnvironmentVariable]?.trim().toLowerCase() === "true";
const providerHarnessPath = process.env.MCPVAL_PROVIDER_HARNESS?.trim();
const providerAuthorizationKeyPath = process.env.MCPVAL_PROVIDER_AUTHORIZATION_KEY?.trim();
const providerConformanceResultsPath = process.env.MCPVAL_OFFICIAL_CONFORMANCE_RESULTS?.trim();
const comprehensiveMode = process.env.MCPVAL_COMPREHENSIVE_EXECUTION_MODE?.trim().toLowerCase();
const identityBaselinePath = process.env.MCPVAL_IDENTITY_BASELINE?.trim();
const validationId = process.env.MCPVAL_VALIDATION_ID?.trim();

function operatorLimit(name: string, fallback: number, minimum = 1, maximum = Number.MAX_SAFE_INTEGER): number {
  const value = process.env[name];
  if (value === undefined) return fallback;
  const parsed = Number(value);
  if (!/^\d+$/.test(value) || !Number.isSafeInteger(parsed) || parsed < minimum || parsed > maximum)
    throw new Error(`${name} must be an integer between ${minimum} and ${maximum}.`);
  return parsed;
}

const maximumCliOutputBytes = operatorLimit("MCPVAL_MAX_CLI_OUTPUT_BYTES", 1024 * 1024, 1024, 16 * 1024 * 1024);
// Allow room for structured evidence and its text projection, without multiplying by queue capacity.
const maximumStdioMessageBytes = Math.max(8 * 1024 * 1024, 4 * maximumCliOutputBytes);
const artifactRoot = process.env.MCPVAL_ARTIFACT_DIRECTORY;
const artifactOptions = {
  retentionSeconds: operatorLimit("MCPVAL_ARTIFACT_RETENTION_SECONDS", 86_400, 1, 2_592_000),
  maximumBytes: operatorLimit("MCPVAL_ARTIFACT_MAX_BYTES", 256 * 1024 * 1024, 1024, 1024 * 1024 * 1024),
  maximumBundles: operatorLimit("MCPVAL_ARTIFACT_MAX_BUNDLES", 128, 1, 4096),
  maximumArtifactBytes: operatorLimit("MCPVAL_ARTIFACT_MAX_FILE_BYTES",
    Math.floor((maximumStdioMessageBytes - 64 * 1024) * 3 / 4), 1024,
    Math.floor((maximumStdioMessageBytes - 64 * 1024) * 3 / 4)),
};

export const config = {
  artifactStore: artifactRoot === undefined ? undefined : new ArtifactStore({ root: artifactRoot, ...artifactOptions }),
  artifactOperationTimeoutMs: 30_000,
  credentialAliases: parseCredentialAliases(process.env.MCPVAL_CREDENTIAL_ALIASES),
  contextDirectory: loadContextDirectory(process.env.MCPVAL_CONTEXT_DIRECTORY),
  /** CLI command name to invoke */
  cliCommand: "mcpval",

  /** Environment variable to override CLI path */
  cliPathEnvVar: "MCPVAL_CLI_PATH",

  /** Default timeout for CLI execution in milliseconds */
  defaultTimeoutMs: operatorLimit("MCPVAL_CLI_TIMEOUT_MS", 120_000, 1, 3_600_000),
  cliVersionTimeoutMs: 10_000,
  maximumCliOutputBytes,
  maximumStdioMessageBytes,
  processTerminationGraceMs: 2_000,
  processCleanupTimeoutMs: 7_500,
  processExitPollMs: 25,
  maximumConcurrentCliOperations: operatorLimit("MCPVAL_MAX_CONCURRENT_OPERATIONS", 2),
  maximumQueuedCliOperations: operatorLimit("MCPVAL_MAX_QUEUED_OPERATIONS", 16, 0),
  stdioWriteTimeoutMs: operatorLimit("MCPVAL_STDIO_WRITE_TIMEOUT_MS", 10_000, 1, 2_147_483_647),
  maximumPendingStdioBytes: operatorLimit("MCPVAL_MAX_PENDING_STDIO_BYTES", maximumStdioMessageBytes,
    maximumStdioMessageBytes, 64 * 1024 * 1024),
  cliEnvironment: {
    runtime: [
      "PATH", "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT",
      "TMPDIR", "TMP", "TEMP", "APPDATA", "LOCALAPPDATA", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
      "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86", "DOTNET_ROOT_ARM64", "DOTNET_ROOT(x86)",
      "DOTNET_CLI_HOME", "DOTNET_ROLL_FORWARD", "DOTNET_MULTILEVEL_LOOKUP", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT",
      "LANG", "LC_ALL", "LC_CTYPE", "TZ", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS", "NODE_USE_SYSTEM_CA",
      "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy",
    ],
    assessment: [
      "MCPVAL_TOKEN",
      "MCPVAL_PROVIDER_HARNESS", "MCPVAL_PROVIDER_AUTHORIZATION_KEY", "MCPVAL_OFFICIAL_CONFORMANCE_RESULTS",
      "MCPVAL_COMPREHENSIVE_EXECUTION_MODE", "MCPVAL_IDENTITY_BASELINE", "MCPVAL_VALIDATION_ID",
    ],
    signing: ["MCPVAL_ATTESTATION_PRIVATE_KEY_PEM"],
  },

  /** Explicit authority for the wrapper to launch user-supplied local MCP commands. */
  localExecution: {
    environmentVariable: localExecutionEnvironmentVariable,
    enabled: localExecutionEnabled,
    disabledMessage:
      `Local MCP command execution is disabled. Validate a remote HTTPS endpoint, or set ${localExecutionEnvironmentVariable}=true when starting this wrapper in an isolated environment after reviewing the exact command.`,
  },

  /** Operator-owned provider assurance inputs. Paths are never accepted from agent tool arguments. */
  providerAssurance: {
    harnessPath: providerHarnessPath,
    authorizationKeyPath: providerAuthorizationKeyPath,
    conformanceResultsPath: providerConformanceResultsPath,
    executionMode: "standard" as const,
    enabled: Boolean(
      providerHarnessPath &&
      providerAuthorizationKeyPath &&
      providerConformanceResultsPath &&
      process.env.MCPVAL_ATTESTATION_PRIVATE_KEY_PEM),
  },

  comprehensiveAssurance: {
    conformanceResultsPath: providerConformanceResultsPath,
    identityBaselinePath,
    validationId,
    executionMode: "standard" as const,
    enabled: comprehensiveMode === "standard" && Boolean(providerConformanceResultsPath && identityBaselinePath && validationId),
  },

  /** MCP server metadata */
  server: {
    name: "mcpval",
    title: "MCP Validator Local MCP",
    version: packageVersion,
    description: localExecutionEnabled
      ? "Local MCP server that wraps the mcpval CLI to validate remote endpoints and explicitly authorized local commands."
      : "Local MCP server that wraps the mcpval CLI to validate remote MCP endpoints.",
    websiteUrl: "https://github.com/navalerakesh/mcp-validation-security/tree/main/mcpval-mcp",
    instructions:
      localExecutionEnabled
        ? `Use health_check first for a quick bootstrap and protocol check. Use discover for remote HTTP MCP endpoints when you need a capability catalog. Use validate for evidence-first assurance assessment. Validation defaults to comprehensive and fails closed without required execution admission and conformance evidence. Select assurance=inventory explicitly; it uses safe mode and reports unperformed active security, execution, and load coverage as incomplete. Report detail does not grant execution permission. Local commands execute with this process's privileges because ${localExecutionEnvironmentVariable}=true; review each command and run this wrapper in an isolated environment.`
        : `Use health_check first for a quick bootstrap and protocol check. Use discover for remote HTTP MCP endpoints when you need a capability catalog. Use validate for evidence-first assurance assessment. Validation defaults to comprehensive and fails closed without required execution admission and conformance evidence. Select assurance=inventory explicitly; it uses safe mode and reports unperformed active security, execution, and load coverage as incomplete. Report detail does not grant execution permission. Provide an absolute remote MCP endpoint URL. Local command execution is disabled unless the operator restarts this wrapper with ${localExecutionEnvironmentVariable}=true in an isolated environment.`,
  },
} as const;
