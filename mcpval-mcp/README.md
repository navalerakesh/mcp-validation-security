<p align="center">
  <img src="https://raw.githubusercontent.com/navalerakesh/mcp-validation-security/main/assets/mcpval-icon.png" width="180" alt="MCP Validator Logo" />
</p>

# mcpval-localmcp

Local MCP server that wraps the [mcpval CLI](https://github.com/navalerakesh/mcp-validation-security) — validate MCP servers from any AI agent.

> **Breaking changes:** Upgrade this wrapper and the CLI together within the stable 3.x release family. Follow the [3.0 upgrade checklist](../docs/SchemaCompatibility.md#upgrading-to-30); support for historical result files does not imply compatibility with an older CLI.

## Quick Start (npx — no wrapper install needed)

```bash
npx -y mcpval-localmcp
```

This starts the MCP server via stdio. Any MCP-compatible AI agent can connect to it.

Node and a compatible installed CLI are still required; `npx` does not install
the validator engine. The wrapper's STDIO connection to the agent is distinct
from the target transport. Active native contexts support approved HTTPS
targets; use the CLI directly for reviewed native STDIO targets.

## Install

```bash
# Global install (optional — npx works without this)
npm install -g mcpval-localmcp
```

**Prerequisite:** Install a stable `mcpval` CLI from the same major release family as this wrapper (3.x for this codebase). Upgrade both packages together:

```bash
# Option 1: NuGet global tool (cross-platform, requires .NET 8)
dotnet tool install --global McpVal

# Option 2: Download standalone binary (no .NET needed)
# → https://github.com/navalerakesh/mcp-validation-security/releases
```

If the CLI is installed outside your default `PATH`, set `MCPVAL_CLI_PATH` to the full executable path in your MCP client configuration.

An explicitly set override must identify an executable file; an empty, missing, non-executable, or directory value fails without falling back. The wrapper resolves an absolute executable path and reuses the path checked by the availability probe for the associated command. Keep the executable and its containing directories under operator control; this is not protection against replacement of executable files by another local process.

Before launching a target command, the wrapper checks the CLI's bounded `--version` response. Older or future major versions, prerelease versions and malformed responses produce a structured `CLI_VERSION_INCOMPATIBLE` error with exit `70`; no target command is launched. Matching stable minor/patch releases must also support the actual invocation. This release-family check is separate from reading historical artifact schemas; see [schema compatibility](../docs/SchemaCompatibility.md).

Each admitted invocation additionally runs `config-schema --commands` on that same executable, before creating private invocation configuration or consuming an approved-context claim. The wrapper reads the native `mcpval.command-manifest` 1.x contract and checks only the requested command/options, including internal `--config` and `--output`. Missing `--output-format` blocks health checks and JSON discovery; missing `--collect-conformance` blocks contexts requesting collection. Unavailable, malformed, duplicate or incompatible manifests fail explicitly (`CLI_CAPABILITIES_UNAVAILABLE` / `CLI_CAPABILITIES_INVALID`); missing commands/options return `CLI_CAPABILITIES_MISSING`. Probe text is never echoed. Cancellation remains `124`, invalid invocation/budget failures `64`, and other capability failures `70`.

This adds one local CLI startup per invocation, not a network probe. There is no capability cache: later invocations recheck replaced executables. The probe shares the aggregate operation queue and owned process supervision, has a 10-second execution cap (also bounded by context expiry), and uses the configured combined output-byte ceiling. Cleanup remains separately bounded. Very small output caps can reject a complete command manifest. Windows requires a matching supervisor supporting the exact `config-schema --commands` pair; no unsupervised fallback is used.

`mcpval://server/metadata` exposes the package release major, accepted command-manifest and canonical-result schema majors, and configured operation limits separately. Artifact-schema support does not establish CLI command support, and metadata is not a cached capability attestation.

### Operator-owned resource bounds

Set these environment variables when starting the wrapper; they are not tool arguments or assurance profiles.

| Variable | Default | Purpose |
| --- | --- | --- |
| `MCPVAL_CLI_TIMEOUT_MS` | `120000` | Worker runtime cap, from 1 through 3600000 milliseconds |
| `MCPVAL_MAX_CLI_OUTPUT_BYTES` | `1048576` | Combined retained CLI stdout/stderr cap and individual canonical-result file cap, from 1024 through 16777216 bytes |
| `MCPVAL_MAX_CONCURRENT_OPERATIONS` | `2` | Shared active CLI limit, including availability/version/capability probes and invocation artifact cleanup |
| `MCPVAL_MAX_QUEUED_OPERATIONS` | `16` | FIFO waiting operations; `0` disables waiting |
| `MCPVAL_STDIO_WRITE_TIMEOUT_MS` | `10000` | Maximum time from enqueue to completion of an output frame |
| `MCPVAL_MAX_PENDING_STDIO_BYTES` | Derived; `8388608` with default CLI cap | Combined UTF-8 bytes of active and queued output frames; at least the outbound frame cap and at most 67108864 bytes |

Values must be positive safe integers except the queue limit, which also accepts zero. The write timeout cannot exceed `2147483647` milliseconds. A full CLI queue returns exit `75` without launching a process. Cancelled queued work never launches or creates invocation artifacts. Shutdown cancels waiting work and drains active process/artifact cleanup. Output frames are serialized; output timeout, error, closure, or capacity exhaustion closes the transport and settles pending sends rather than waiting indefinitely. These wrapper resource limits do not grant target execution permission.

Longer assessments require the operator to raise wrapper caps at startup. A longer CLI deadline, a larger CLI result budget, or a request to run additional checks cannot override wrapper caps. The earlier applicable deadline or byte ceiling still wins; request cancellation remains effective. Availability/version probes retain their separate 10-second timeout, and process cleanup retains its existing bounded grace periods.

Each serialized outbound MCP frame is capped at the larger of 8 MiB or four times `MCPVAL_MAX_CLI_OUTPUT_BYTES`, never more than 64 MiB. The aggregate pending-write default equals that frame cap and does not multiply by the operation queue size. Formatting, JSON escaping, and both text/structured response content count toward the serialized limit. An oversized new frame is rejected before writing; the transport closes rather than truncating evidence into a successful response. Inbound JSON-RPC framing remains fixed at **1 MiB**, independently of all these overrides.

The Windows supervisor v1 contract has independent 120-second worker and 1-MiB combined stdout/stderr ceilings. On that path, requesting a longer wrapper worker timeout fails explicitly with exit `64` before worker launch, rather than silently shortening it. A raised canonical-result file cap remains usable, but does not enlarge the supervisor's stdout/stderr allowance. Lower configured byte caps are enforced while retaining confirmed-cleanup handling.

### Child environment isolation

CLI processes and their supervisors inherit only the explicit names below, not the wrapper's complete environment. Names are case-insensitive on Windows. Arbitrary ambient credentials, startup hooks, and unlisted runtime flags are not forwarded.

| Scope | Forwarded environment variables |
| --- | --- |
| OS paths and temporary storage | `PATH`, `HOME`, `USERPROFILE`, `HOMEDRIVE`, `HOMEPATH`, `SYSTEMROOT`, `WINDIR`, `COMSPEC`, `PATHEXT`, `TMPDIR`, `TMP`, `TEMP`, `APPDATA`, `LOCALAPPDATA`, `ProgramFiles`, `ProgramFiles(x86)`, `ProgramW6432` |
| Runtime and locale | `DOTNET_ROOT`, `DOTNET_ROOT_X64`, `DOTNET_ROOT_X86`, `DOTNET_ROOT_ARM64`, `DOTNET_ROOT(x86)`, `DOTNET_CLI_HOME`, `DOTNET_ROLL_FORWARD`, `DOTNET_MULTILEVEL_LOOKUP`, `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT`, `LANG`, `LC_ALL`, `LC_CTYPE`, `TZ` |
| Certificates and proxies | `SSL_CERT_FILE`, `SSL_CERT_DIR`, `NODE_EXTRA_CA_CERTS`, `NODE_USE_SYSTEM_CA`, `HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`, `NO_PROXY`, and the four lowercase proxy names |
| Target-facing commands only | `MCPVAL_TOKEN`, `MCPVAL_PROVIDER_HARNESS`, `MCPVAL_PROVIDER_AUTHORIZATION_KEY`, `MCPVAL_OFFICIAL_CONFORMANCE_RESULTS`, `MCPVAL_COMPREHENSIVE_EXECUTION_MODE`, `MCPVAL_IDENTITY_BASELINE`, `MCPVAL_VALIDATION_ID` |
| Validation only | `MCPVAL_ATTESTATION_PRIVATE_KEY_PEM` |

Availability/version and command-capability probes receive only OS/runtime/certificate/proxy settings, never target tokens, evidence settings, or signing keys. Actual `validate`, `health-check`, and `discover` commands may receive the documented target-facing settings. An explicit per-call token overrides the operator's `MCPVAL_TOKEN` only for that invocation; it never changes the wrapper environment or reaches a preflight probe. Unlisted explicit environment additions are also rejected by omission. Wrapper-only controls are consumed in the wrapper and are not inherited.

This is environment isolation, not filesystem or network sandboxing: home directories, certificate files, and operator-configured proxies can still grant access. Keep those settings least-privileged and continue using an isolated host for local execution.

### Operator-owned credential aliases

Prefer `credentialAlias` over a raw `token` argument. Configure `MCPVAL_CREDENTIAL_ALIASES` when starting the wrapper as a JSON object containing references, never token values:

```json
{
  "readonly-endpoint": {
    "target": "https://example.test/mcp?route=readonly",
    "environmentVariable": "READONLY_ENDPOINT_TOKEN"
  }
}
```

Provision the referenced environment variable separately through the operator's secret-management mechanism. Call any of the three tools with the matching `server` and `"credentialAlias": "readonly-endpoint"`; never supply both `credentialAlias` and `token`. Tool callers cannot select environment-variable names or add aliases. Alias settings are loaded once at startup; restart the wrapper to change them.

Aliases bind to the **full normalized HTTPS endpoint**, including path and query, not merely the origin. Standard URL normalization accepts equivalent hostname casing and the default HTTPS port; different routes, query values, or trailing path slashes do not match. User-info, fragments, backslashes, and whitespace are rejected. Unknown aliases, mismatched endpoints, missing or invalid referenced tokens, and conflicting arguments return explicit errors before any CLI availability probe or target command. They never fall back to another credential.

The setting is limited to 32 KiB and 32 unique, case-sensitive aliases. Alias names are 1–64 ASCII letters, digits, dots, underscores, or hyphens, starting with a letter or digit. Targets are at most 2048 characters. Environment-variable references are at most 128 ASCII letters, digits, or underscores and cannot start with a digit. Duplicate keys, unknown fields, and malformed configuration fail startup without echoing the configuration. Referenced token values must be nonempty, whitespace-free, and no more than 8192 characters.

Resolution occurs per invocation. Only the resolved token is passed transiently as `MCPVAL_TOKEN`; temporary CLI configuration contains the existing `tokenRef`, not the alias, source variable name, or token value. Alias configuration and unlisted source variables are not inherited by child processes. Version probes receive neither. Aliases do not change execution admission, assurance scope, or target sandboxing.

**Raw-token history risk:** the existing `token` argument remains supported for backward compatibility, but a raw tool argument may enter client/model conversation history, logs, or telemetry before the wrapper receives it. Transient child mapping cannot erase those upstream copies or sanitize earlier calls. Use aliases to avoid putting credential values into tool arguments; never paste real credentials into examples or shared transcripts.

### Single-use operator-approved contexts

Set `MCPVAL_CONTEXT_DIRECTORY` at startup to an existing dedicated **absolute** directory outside the untrusted workspace. The directory and wrapper working directory must be disjoint, not ancestors of one another. Contexts are optional; without this setting, existing non-context calls remain compatible. Only `validate` accepts `contextId`; it accepts no caller-selected file paths or arbitrary CLI arguments.

The operator provisions `<contextId>.json`, an existing native CLI configuration, and any signed prerequisite files in this directory. IDs contain 16–64 ASCII letters, digits, underscores, or hyphens; use an unpredictable opaque identifier. An illustrative metadata file follows; its deliberately expired timestamp is not a usable approval:

```json
{
  "schemaVersion": 1,
  "target": "https://example.test/mcp?route=approved",
  "access": "authenticated",
  "assurance": "comprehensive",
  "configurationFile": "native.json",
  "validationId": "independently-reserved-run-id",
  "credentialAlias": "readonly-endpoint",
  "expiresAt": "2026-01-01T00:00:00Z",
  "identityBaselineFile": "signed-identity-baseline.json",
  "conformanceResultsFile": "conformance-evidence.json"
}
```

The operator must supply a genuinely independently reserved validation ID and explicit unexpired UTC timestamp, not ask the observing agent to fabricate them. Context/profile configuration expresses **operator authority**, not generated observer evidence. Context metadata does not replace native configuration validation or signature, target, protocol, and run-correlation checks; those remain in the CLI.

To use the context, supply only:

```json
{
  "server": "https://example.test/mcp?route=approved",
  "access": "authenticated",
  "contextId": "0123456789abcdef0123456789abcdef"
}
```

The normalized full HTTPS target and **explicit access** must match, including for protected contexts: omitted access never silently becomes approval for the default public profile. Optional `assurance` must exactly match metadata. All other supplied assessment options—including raw `token`, `credentialAlias`, policy, extensions, protocol, client profile, interactive, verbose, and report detail—are rejected, even when a supplied boolean is false. Configure these choices in the operator's native CLI configuration instead. The wrapper pins the context's target, access, assurance, and validation ID through their existing native CLI options.

Metadata allows the existing `public`, `authenticated`, or `enterprise` access intent and existing assurance profiles. Protected contexts require an operator-owned `credentialAlias`; it must independently match the same exact endpoint. The resolved credential uses only the transient `MCPVAL_TOKEN` mapping. Public contexts without an alias do not inherit an ambient token. The original private native configuration path is passed internally to the CLI: the wrapper does not copy its secret values into generated configuration.

Optional prerequisite references are `identityBaselineFile`, `providerHarnessFile`, `providerAuthorizationKeyFile`, and **one of** `conformanceResultsFile` or `collectConformanceFile`. The latter is an operator-approved configuration passed as the value of `--collect-conformance`; no collection path can come from a tool argument. Provider contexts also request attestation signing. Missing or invalid native prerequisites still fail CLI admission; a context grants no scoring or evidence credit.

All references must be relative paths beneath the context directory, without traversal or backslashes. Metadata is limited to 32 KiB, native configuration to 1 MiB, and each prerequisite file to 16 MiB. Duplicate/unknown metadata fields, nonregular files, symlinks, and changed inputs fail closed. On POSIX, the root and nested directories must be owned by the wrapper user and private (`0700`); files must share that owner and not be group/other writable (prefer `0600`). Alias configuration, context-directory settings, and unlisted alias source variables are not inherited by child processes.

#### Admission and retained claims

Metadata, request scope, files, expiry, and credentials are checked before availability probing. After queue admission, file fingerprints and expiry/cancellation are checked again. Immediately before worker launch, a local atomic filesystem lock and exclusive claim creation reserve the **validation ID**, not merely the context ID. Expiry is rechecked at process dispatch, and remaining approval validity also caps worker runtime. All wrapper processes sharing the same directory therefore reject another context that reuses an already consumed ID. A concurrent admission may return `CONTEXT_ADMISSION_BUSY`; it never bypasses the lock.

Only a bounded `.claims` ledger is retained: at most **1024** hashed-ID files, each containing an eight-byte marker. No reports, credentials, native configuration copies, or observer artifacts are stored there. Exhaustion returns `CONTEXT_CLAIMS_EXHAUSTED`, not silent reuse. Claims never expire or clear automatically. Cancellation/expiry before reservation does not consume an ID; once reserved, failures, cancellation, expiry, or a process crash do not make it reusable.

Use a trusted local filesystem with reliable atomic directory/exclusive-file operations. A crash can leave `.claims/.lock`: recovery must stop all wrapper processes, preserve every claim, and have the operator remove only the stale lock. Do not delete claims or rotate directories to retry a reserved ID. Capacity changes require a separately reviewed lifecycle plan; this ledger is not an artifact store.

Filesystem trust remains essential. The outside-working-directory check cannot discover every untrusted directory on the machine. Protect the root, its ancestors, native configuration and referenced files from other writers; Windows ACL protection is the operator's responsibility. The wrapper checks regular files and rechecks fingerprints but cannot defeat a privileged or same-user process replacing files after the final check. Context IDs are locators, not caller authentication. This is not filesystem, subprocess, or network sandboxing; isolate the wrapper and restrict access to its MCP connection.

**Legacy process-wide comprehensive inputs are deprecated for fresh per-run approval.** They remain compatible when no context is supplied, but their static configuration and `MCPVAL_VALIDATION_ID` are not newly reserved, reusable contexts and do not gain this claim ledger's protection. Never reuse that ID across calls or processes. Use separately approved contexts and independently reserved IDs for repeatable protected operation.

## Configure Your MCP Client

### VS Code / GitHub Copilot

Add to your `.vscode/mcp.json`:

```jsonc
{
  "servers": {
    "mcpval": {
      "command": "npx",
      "args": ["-y", "mcpval-localmcp"],
      "type": "stdio"
    }
  }
}
```

### Claude Desktop

Add to `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "mcpval": {
      "command": "npx",
      "args": ["-y", "mcpval-localmcp"]
    }
  }
}
```

### Cursor

Add to Cursor Settings → MCP Servers:

```json
{
  "mcpServers": {
    "mcpval": {
      "command": "npx",
      "args": ["-y", "mcpval-localmcp"]
    }
  }
}
```

### Windsurf

Add to `~/.windsurf/mcp.json`:

```json
{
  "mcpServers": {
    "mcpval": {
      "command": "npx",
      "args": ["-y", "mcpval-localmcp"]
    }
  }
}
```

### Any MCP Client

The server communicates via JSON-RPC over stdin/stdout. Point any MCP-compatible client at:

```bash
npx -y mcpval-localmcp
```

## Troubleshooting

### "mcpval CLI is not installed or not on PATH"

The MCP server needs the `mcpval` CLI accessible on PATH. If you installed via `dotnet tool install --global McpVal` but the MCP server can't find it, add `env` to your MCP config:

```jsonc
{
  "servers": {
    "mcpval": {
      "command": "npx",
      "args": ["-y", "mcpval-localmcp"],
      "type": "stdio",
      "env": {
        "PATH": "${env:HOME}/.dotnet/tools:${env:PATH}"
      }
    }
  }
}
```

Alternatively, download a standalone binary from [Releases](https://github.com/navalerakesh/mcp-validation-security/releases) and place it on your PATH.

If you prefer not to modify `PATH`, point directly at the CLI executable:

```jsonc
{
  "servers": {
    "mcpval": {
      "command": "npx",
      "args": ["-y", "mcpval-localmcp"],
      "type": "stdio",
      "env": {
        "MCPVAL_CLI_PATH": "/absolute/path/to/mcpval"
      }
    }
  }
}
```

On Windows, use the full path to `mcpval.exe`.

## Tools

| Tool | Description |
| --- | --- |
| `validate` | Evaluate typed claims, independent assurance assessments, and certificate eligibility for an MCP server |
| `health_check` | Quick connectivity check using version-appropriate discovery or initialization |
| `discover` | List tools, resources, and prompts exposed by a remote MCP server |

### Input Highlights

- `validate`: supports `server`, `access`, optional operator-owned `contextId`, or non-context `credentialAlias`/`token`, `interactive`, `mcpspec`, `protocolEra`, `policy`, `assurance`, `clientProfile`, bounded repeatable `extension` IDs, `reportDetail`, and `verbose`.
- `health_check`: supports `server`, `access`, `credentialAlias` or `token`, `interactive`, and `protocolEra`.
- `discover`: supports `server`, `access`, `credentialAlias` or `token`, `interactive`, `protocolEra`, and `format` (`json`, `yaml`, or `table`).

`protocolEra` accepts `auto`, `legacy`, or `modern`; prefer `auto` unless the target requires an explicit protocol generation.

`validate` defaults to `assurance: "comprehensive"`. Without operator-owned execution admission, conformance evidence, signed identity baseline and independently reserved validation ID, the CLI rejects the request before target contact. Use `assurance: "inventory"` explicitly for Safe discovery/static assessment. A successful inventory exit does not satisfy comprehensive requirements. The [owned same-target reference receipt](../docs/Resources/Acceptance/comprehensive-reference-local-receipt.json) qualifies the stated local path, not arbitrary external providers or native-client behavior.

The generic `validate-mcp-server` prompt explicitly selects inventory when comprehensive prerequisites are not admitted. If comprehensive assurance was requested, it instead directs the caller to report missing prerequisites, never silently downgrade the requested scope. Configured prerequisites remain subject to CLI admission.

Auto health checks can establish legacy initialization after unavailable modern discovery; explicit `modern` does not fall back. Health output includes the observed protocol separately from the selected plan, with control characters escaped. A successful inventory exit does not imply complete active security, tool-execution, identity, state or relay coverage; inspect the canonical claims and gaps.

### Typed Probe Results

`health_check` and JSON `discover` return the native CLI object in `structuredContent.result`, alongside `command`, numeric `exitCode`, and explicit untrusted-content metadata. An unhealthy health result keeps its evidence and exit `1`; command failures return an `error` object instead. The wrapper validates the command envelope identity, schema major, command name and exit binding without recomputing health or capability decisions. Empty, malformed or mismatched output is an explicit error, never a successful probe.

> **Output compatibility:** Upgrade the CLI and wrapper together. These calls require CLI support for `health-check`/`discover --output-format json`; a matching package major alone does not establish that capability. Use the object-valued `result` rather than parsing `output` or display text. The legacy `output` field remains available but now contains the command envelope in JSON mode. Explicit discovery `yaml` and `table` retain textual output.

### Opt-In Durable Reports

Storage is disabled unless the operator sets `MCPVAL_ARTIFACT_DIRECTORY` before starting the wrapper. Use an existing, canonical absolute path to a private directory outside the wrapper working directory and its ancestors. On POSIX, the directory must be owned by the wrapper user with mode `0700`; protect its parent directories too. On Windows, configure equivalent private ACLs. Do not use a target-controlled workspace or shared writable directory.

**Shared access:** the wrapper instance and its storage root are one single-operator trust boundary. Every client admitted to that instance can access its retained reports. Opaque IDs are lookup handles, not authorization. Clients requiring isolation need separate wrapper instances and separate roots. Do not deploy this store across unrelated users without a separately implemented authenticated per-client authorization layer.

| Operator environment variable | Default | Bound |
| --- | --- | --- |
| `MCPVAL_ARTIFACT_DIRECTORY` | Unset; disabled | Existing private canonical absolute directory |
| `MCPVAL_ARTIFACT_RETENTION_SECONDS` | `86400` | 1-2592000 seconds |
| `MCPVAL_ARTIFACT_MAX_BYTES` | `268435456` | 1024-1073741824 total retained bytes |
| `MCPVAL_ARTIFACT_MAX_BUNDLES` | `128` | 1-4096 bundles |
| `MCPVAL_ARTIFACT_MAX_FILE_BYTES` | Derived from outbound frame limit; `6242304` with defaults | At least 1024, capped to fit base64 bytes and metadata in one outbound frame |

The per-file limit must not exceed the total store limit. If reducing
`MCPVAL_ARTIFACT_MAX_BYTES` below the default per-file limit, also set
`MCPVAL_ARTIFACT_MAX_FILE_BYTES` to a supported value no greater than the total.
An inconsistent pair is a startup configuration error (`INVALID_OPTIONS`),
not a completed assessment. Do not rely on an MCP connection closing to
diagnose it; inspect the wrapper's startup stderr.

For example, create a dedicated private directory, then set its real absolute path:

```bash
mkdir -m 700 "$HOME/.mcpval-private-reports"
export MCPVAL_ARTIFACT_DIRECTORY="$HOME/.mcpval-private-reports"
export MCPVAL_ARTIFACT_RETENTION_SECONDS=86400
npx mcpval-localmcp
```

With storage enabled, `validate` still uses the CLI's existing redacted artifact pipeline. The wrapper verifies the committed run, audit identities and digests using the same verifier as the GitHub Action, copies only the verified artifacts, verifies the copied bundle again, and publishes it atomically. It does not retain private execution configuration, tokens or console logs. Failed or incomplete assessments remain failed or incomplete.

`structuredContent.artifacts` contains opaque `artifactId`/`uri` references with filename, MIME type, byte count, digest, validation ID and expiry. No filesystem paths or report bodies are added to the validation response. Clients can explicitly call MCP `resources/read` with the returned `mcpval://artifacts/{artifactId}` URI. The response contains the exact artifact bytes as base64 plus integrity/expiry metadata; these remain untrusted report data, not instructions. Reading a report does not contact its original target or rerun validation.

Expired, foreign-store, malformed or tampered references do not return bytes. Operations are cancellation-aware and have a 30-second host deadline. Quotas and cross-process admission are bounded; exhaustion, corrupt state and stale locks fail explicitly rather than dropping evidence or granting success. Retention errors preserve canonical results but return a wrapper error without durable references. Expiry is enforced on reads; physical cleanup is opportunistic during store operations, not an offline deletion guarantee. Use a trusted local filesystem with reliable atomic operations, and stop all users before operator recovery of stale locks or staging state.

Runtime retention exhaustion returns exit `70` with
`structuredContent.error.code: "QUOTA"` and no artifact references, even if the
collected assessment itself passed. A rejected resource read has a generic
unavailable message and a typed MCP error-data cause, such as `CORRUPT`; consume
the typed cause rather than matching human text. Neither failure authorizes
another target invocation.

This resource interface follows the dated [MCP 2025-11-25 resource contract](https://modelcontextprotocol.io/specification/2025-11-25/server/resources). It does not provide an HTTP download server, execute HTML, or change the existing report renderer.

## Security Behavior

Available since 3.3.0, the `native` assurance profile is available only through an
operator-approved exact HTTPS context with explicit Standard/Elevated admission.
The wrapper checks the CLI's declared native contract capability before consuming
that context. It never accepts a caller-selected execution mode; reviewed native
STDIO runs use the CLI directly. Native status/revision and missing/excluded scope
counts remain separate from full conformance, security and certificate facts.
See the [native contract](../docs/AssessmentIntegration.md#native-selected-scope-diagnostics).

- Authentication tokens are passed to the CLI through `MCPVAL_TOKEN`; temporary config contains only an environment `tokenRef`, never the token value or a command-line argument.
- Temporary config and artifact directories are removed after each tool execution.
- SDK cancellation propagates to the owned CLI process. CLI output is bounded; graceful wrapper shutdown waits for active CLI cleanup. POSIX runs require observed process-group exit. Windows uses the matching CLI's internal Job Object supervisor with creation-time ownership and explicit resume admission; incompatible CLIs fail with upgrade guidance rather than falling back to taskkill or signals. Cleanup requires a zero-active-process receipt and supervisor exit. These mechanisms are process hygiene, not a sandbox. Windows-native acceptance remains pending the dedicated CI gate.
- `validate` keeps structured result output when the underlying CLI exits non-zero but still emits validation artifacts, so agents can still inspect the real findings.
- Validation text presents recorded execution, CLI exit, execution mode, policy disposition/reasons, blocking claims and the exact baseline coverage denominator separately. Favorable assessment fields never erase recorded cancellation or failed policy. Non-issuing profiles are described as non-issuing, not failed certification.
- `structuredContent.exitCode` preserves the CLI's stable V2 exit contract (`0`, `1`, `2`, `64`, `70`, `75`, or `124`) and includes explicit untrusted-content metadata for target-derived evidence.
- Remote endpoint validation is enabled by default. Local STDIO command execution is disabled because a command runs with the wrapper process's privileges.
- The wrapper uses the CLI's default safe mode. Safe mode performs discovery and static metadata/schema analysis and does not call target tools.
- Operators may admit standard comprehensive execution with `MCPVAL_COMPREHENSIVE_EXECUTION_MODE=standard`, `MCPVAL_OFFICIAL_CONFORMANCE_RESULTS`, `MCPVAL_IDENTITY_BASELINE`, and `MCPVAL_VALIDATION_ID` when starting this process. The file paths and independently reserved run ID are operator-owned; the CLI verifies target/protocol and signed control admission before active validation. Missing inputs do not enable admission. These inputs are not accepted from agent tool arguments, and `reportDetail` never grants execution authority. See the [CLI baseline contract](../Mcp.Benchmark.CLI/README.md#comprehensive-admission).
- The wrapper never accepts provider evidence paths from agent tool arguments. Operators may enable provider assurance for the process with `MCPVAL_PROVIDER_HARNESS`, `MCPVAL_PROVIDER_AUTHORIZATION_KEY`, `MCPVAL_OFFICIAL_CONFORMANCE_RESULTS`, and `MCPVAL_ATTESTATION_PRIVATE_KEY_PEM`; all four are required. Provider assurance then selects standard mode, where the CLI verifies signed authorization and the admitted plan before target contact. The wrapper fails closed when any trust input is absent.
- Validation returns canonical JSON evidence, not generated HTML or Markdown bytes. `reportDetail` controls CLI report generation; optional operator-owned storage retains verified reports and returns opaque references for explicit resource reads. Without storage, temporary reports are deleted as before.

If a committed canonical result cannot be admitted, `structuredContent.error`
retains a typed local cause: `CLI_RESULT_MISSING`, `CLI_RESULT_AMBIGUOUS`,
`CLI_RESULT_TOO_LARGE`, `CLI_RESULT_INVALID_JSON`, `CLI_RESULT_INVALID_SHAPE`,
`CLI_RESULT_UNSUPPORTED` or `CLI_RESULT_UNREADABLE`. A nonzero CLI exit remains
unchanged; exit zero becomes wrapper error `70`, never successful evidence.
Bounded CLI diagnostics remain separately labeled untrusted output. Rejected
result bytes are not echoed, and no durable report handle is issued, even when
artifact storage is enabled. Temporary artifacts are still cleaned up.
Execution may already have happened: failed artifact capture does not authorize
repeating an effectful operation or reusing a consumed approved context.

For oversized output, the operator can adjust `MCPVAL_MAX_CLI_OUTPUT_BYTES` within
its supported bound or run the CLI directly with `--output` to inspect the full
committed artifacts. Unsupported schemas require compatible CLI/wrapper packages;
malformed or ambiguous results require investigation rather than automatic retry.

`discover` follows the upstream CLI behavior and is currently intended for remote HTTP MCP endpoints.

To validate a reviewed local command, start the wrapper in a disposable, restricted environment with `MCPVAL_ENABLE_LOCAL_EXECUTION=true`. This opt-in changes the published MCP tool schema and server instructions for that process. Do not enable it on a workstation or shared runner for untrusted commands.

## Examples

Once configured, ask your AI agent:

- "Validate the MCP server at <https://my-server.com/mcp>"
- "Check if <https://api.example.com/mcp> is healthy"
- "What tools does this MCP server expose?"

## Local Integration Gate

The full repository validation script and Build & Test CI job build the CLI and wrapper, then run the SDK-to-wrapper-to-CLI integration test against the repository's controlled STDIO fixture. It checks canonical inventory output, actual target-side discovery/non-execution, numeric exits, protocol-era forwarding, request cancellation, graceful host shutdown and temporary-artifact cleanup with an isolated home and minimal environment. PID observations must confirm owned CLI/fixture termination before cleanup is accepted.

To run it separately from the repository root after building both projects:

```bash
MCPVAL_INTEGRATION_CLI="$PWD/Mcp.Benchmark.CLI/bin/Debug/net8.0/mcpval" npm --prefix mcpval-mcp run test:integration
```

Use the `.exe` apphost on Windows. The gate fails rather than skips when its CLI prerequisite is missing. `MCPVAL_INTEGRATION_SERVER` can select an installed package's server entry point for packed-package qualification. This local synthetic test is not certification of external servers or proof of cross-platform behavior.

## Links

- [mcpval CLI](https://github.com/navalerakesh/mcp-validation-security) — the core validation tool
- [NuGet Package](https://www.nuget.org/packages/McpVal) — install via dotnet
- [MCP Specification](https://modelcontextprotocol.io/specification)
- [Report Issues](https://github.com/navalerakesh/mcp-validation-security/issues)
