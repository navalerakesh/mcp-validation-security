# MCP Validator Feature Matrix

This document summarizes the current product surface for the public `mcpval` CLI.

This matrix describes repository code, including unreleased changes, not publication status. Check the [release channel](https://github.com/navalerakesh/mcp-validation-security/releases) for available artifacts and the [3.0 upgrade checklist](SchemaCompatibility.md#upgrading-to-30) before migrating. Supported behavior and independently qualified assurance are different claims; limitations below remain part of the product scope.

## Command Surface

| Command | Purpose | Status |
| --- | --- | --- |
| `mcpval validate` | Full validation run across protocol, tools, prompts, resources, security, and performance checks | Stable |
| `mcpval health-check` | Fast connectivity and initialization probe | Stable |
| `mcpval discover` | Capability discovery output for debugging and documentation | Stable for HTTP transport |
| `mcpval report` | Offline rendering from saved validation results | Stable |
| `mcpval config-schema` | Configuration schema; `--commands` emits execution-owned CLI option metadata | Included in 3.0.0 |
| `mcpval --list-spec-profiles` | Show embedded MCP spec profiles supported by the current build | Stable |

## Transport Support

| Command | HTTP / HTTPS | STDIO |
| --- | --- | --- |
| `validate` | Supported | Supported |
| `health-check` | Supported | Supported |
| `discover` | Supported | Not yet supported |
| `report` | Offline only | Offline only |

When you need discovery-like evidence for a local STDIO server, use `validate`; it already performs transport-aware bootstrap and capability analysis.

## Protocol Profiles

| Profile | Era | Embedded schema | Current implementation status |
| --- | --- | --- | --- |
| `2026-07-28` / `latest` | Modern, stateless | Supported | Schema registry, official SDK foundation, era-aware planning, and feature applicability are active; remaining feature-specific certificates are tracked in the enterprise renewal plan |
| `2025-11-25` | Legacy, initialized | Supported | Supported |
| `2025-06-18` | Legacy, initialized | Supported | Supported |
| `2025-03-26` | Legacy, initialized | Supported | Supported |
| `2024-11-05` | Legacy, initialized | Supported | Supported |

The CLI prints `requested -> resolved (era)` before active execution. Unsupported or incomplete modern feature evidence must remain visible as unavailable/inconclusive rather than earning a pass.

`--protocol-era auto|legacy|modern` controls negotiation. `legacy` with `latest` resolves to the newest embedded legacy profile; `modern` forces Streamable HTTP; the oldest legacy profile uses SSE; explicit selections fail on unsupported or cross-era negotiation instead of silently downgrading.

Modern runs call `server/discover` before capability collection, validate supported versions/capabilities/result type/cache scope/TTL, and store typed discovery evidence. Normal HTTP and STDIO requests include required per-request protocol version, capability, and client identity metadata; raw malformed probes remain intentionally unenriched.

Modern HTTP transport checks require matching `_meta` and `MCP-Protocol-Version`, reject mismatches with HTTP 400, and validate unsupported versions as HTTP 400 plus JSON-RPC error `-32022` with requested/supported version data. Legacy initialize/session/SSE checks are not applied to modern stateless runs.

Modern JSON-RPC results are typed as `complete`, `input_required`, or invalid. `input_required` is valid only with a non-empty `requestState` or `inputRequests` map; continuation evidence remains unevaluated when a target returns only complete results.

For every modern list surface advertised by `server/discover`, the validator requires `resultType`, `cacheScope`, non-negative `ttlMs`, and the expected collection. It repeats the first page under the same run context and compares canonical SHA-256 fingerprints of ordered items and cursor without persisting target payloads.

Modern subscription checks require `notifications/subscriptions/acknowledged` as the first subscription message with a matching subscription ID. STDIO validation then cancels the long-lived request and requires a correlated complete close result; HTTP validates the first SSE event and closes the bounded probe stream.

Modern discovery records extension identifiers and bounded known settings as typed evidence. Apps (`io.modelcontextprotocol/ui`) receives a Stable server-security pack. Skills (`io.modelcontextprotocol/skills`) receives a non-blocking Beta Preview. Tasks evidence is imported from the pinned official suite; the validator does not duplicate its evolving Beta-to-Core lifecycle RPC scenarios.

Tool input/output schemas and returned `structuredContent` are evaluated with JSON Schema Draft 2020-12 semantics, including `unevaluatedProperties` and `prefixItems`. Resource catalogs have a configuration-owned processing limit; exceeding it produces explicit truncation evidence and an inconclusive result rather than silently scoring an incomplete catalog.

## Validation Coverage

| Area | Coverage |
| --- | --- |
| Protocol | JSON-RPC structure, initialization, capability negotiation, error handling, and response-shape validation |
| Tools | Bounded `tools/list` pagination and exact observed counts; annotations; bounded local-reference/composition guidance; schema-validated synthetic candidates under execution policy |
| Operator result assertion (since 3.3.0) | One private pointer/scalar expectation on an admitted read-only tool's completed result; balanced/strict policy gates wrong or incomplete results from the first run, with distinct typed evidence and comparable baseline recovery. No added invocation permission, business load or workflow orchestration. |
| Prompts | `prompts/list` and `prompts/get` structure, metadata quality, argument guidance, and prompt-safety checks |
| Resources | `resources/list`, `resources/read`, `resources/templates/list`, URI clarity, MIME guidance, and template ergonomics |
| Official conformance | Original pinned companion/import plus explicit `--collect-conformance` adapted collection with separate code provenance, run/target binding, credential intentions, aggregate budgets and retained partial debt. Applicability and qualified runtime/path limits remain explicit; ordinary validation does not launch a runner. |
| MCP Apps | Stable passive tool/UI linkage and settings checks; standard-mode bounded `resources/read` plus HTML5, CSP origin, permission, and executable-content analysis |
| MCP Skills | Beta Preview catalog, manifest, URI, collision, digest/size, and risk-bearing frontmatter checks; explicitly authorized bounded SKILL.md integrity/frontmatter/content analysis |
| Security | Authentication behavior, access-aware enforcement, content safety analysis, and attack simulation coverage |
| Performance | Catalog/request latency, throughput and concurrency; post-3.3.0 candidate adds one explicitly admitted, asserted read workload with separate warm-up and deadlines. No automatic tool selection or target-capacity guarantee |
| Reporting | Console summaries plus Markdown, HTML, JSON, SARIF, JUnit, audit manifests, and optional client-profile/model-evaluation companions from `validate`; HTML, XML, SARIF, and JUnit from `report`. HTML opens with profile-aware framing, tested scope, independent assessments, and an accessible claim distribution. |
| CI gating | Inventory, CI, comprehensive and provider assurance profiles plus advisory, balanced, and strict host policy modes; exits distinguish deterministic failure (`1`), incomplete/review (`2`), usage (`64`), runtime integrity (`70`), target unavailable (`75`), and timeout/cancellation (`124`). Action typed outputs included in 3.0.0 distinguish verified publication/partial/planning/missing/corrupt artifacts while retaining the human-readable default. |

## Execution Modes

| Mode | Active target behavior | Intended use |
| --- | --- | --- |
| `safe` | Discovery and metadata/schema analysis only; no tool calls, resource reads, prompt execution, malformed requests, attack simulation, or load | Default for unknown/public targets and first contact |
| `standard` | Configured active functional and conformance probes | Authorized non-production targets |
| `elevated` | Broadest configured active surface with explicit acknowledgement | Isolated environments with reviewed target ownership |

Incomplete safe-mode evidence produces explicit incomplete claims and a partial/review disposition, not a fabricated failure or provider certificate.

Assurance profile and execution mode are independent. Comprehensive is the default assurance profile and requires explicit active admission and prerequisite evidence; select `--assurance inventory` to use the default Safe mode for a first assessment.

Available since 3.3.0, the `native` profile is the versioned `mcpval.native-selected-scope`
1.0.0 contract. It requires explicit Standard/Elevated admission and mandatory
protocol/catalog evidence, plus configured native checks and recorded baseline
scenario scope. Disabled optional scope is listed without pass credit.
It can be satisfied while full core/security assurance remains incomplete; it
does not issue certificates or promote external, extension, client or
controlled-application evidence. See [native scope](AssessmentIntegration.md#native-selected-scope-diagnostics).

Apps linked-resource reads require standard/elevated mode. Skills content reads require standard/elevated mode plus explicit `--extension io.modelcontextprotocol/skills`; passive Skills catalog analysis remains Preview. Apps HTML is parsed but never rendered, and Skills scripts/instructions are analyzed but never executed.

HTTP response bodies are bounded by `execution.maxResponseBytes` (1 MiB by default, 16 MiB maximum). The normalized value is captured in immutable operation policy state and emitted in the audit manifest; oversized bodies produce explicit failed transport evidence rather than silent truncation or an empty response.

Each CLI command owns an asynchronously disposed dependency-injection scope. HTTP clients, SDK client caches, validators, session builders, and STDIO processes are isolated per command run. STDIO starts only after execution-policy admission, inherits a minimal platform environment, accepts target variables only from explicit server configuration, and terminates its process tree when startup is cancelled or fails.

Subprocess stdout/stderr is byte-bounded while streaming. Authentication CLI overflow terminates the process and cannot yield a credential. STDIO stderr is continuously drained into a fixed-capacity ring, but reports expose only byte count and truncation status, never raw stderr text.

## Result And Finding Model

| Capability | Behavior |
| --- | --- |
| Stable rule IDs | Findings carry stable identifiers for suppression, baselining, and automation |
| Rule-source labeling | Findings distinguish `spec`, `guideline`, and `heuristic` origins |
| Remediation guidance | Findings include remediation text suitable for reports and CI output |
| Structured evidence | Capability checks and interpretation layers attach explicit evidence instead of only free-form text |
| Canonical result object | `ValidationResult` preserves run, assessment, evidence, compatibility, V2 assurance, certificate eligibility, and policy documents without a parallel trust/verdict pipeline |
| Offline report replay | `report` can start from the canonical JSON result or from the Markdown report path that resolves to the sibling JSON snapshot |
| Transient probe calibration | Retryable protocol and tool probe responses are preserved as inconclusive operational evidence instead of being overstated as hard spec failures |

## Client Compatibility Profiles

`validate` can interpret neutral validation evidence against documented client expectations for:

- `claude-code`
- `vscode-copilot-agent`
- `github-copilot-cli`
- `github-copilot-cloud-agent`
- `visual-studio-copilot`
- `all`

These profiles do not mutate the underlying findings. They provide an additional host-specific interpretation layer on top of the same raw evidence set.

Current built-in client profiles are documentation-derived and are explicitly labeled `Interpreted`; executable client verification remains planned and cannot be inferred from these assessments.

Metadata/listing success does not establish tool-call, prompt-get or resource-read contract success. Those requirements need completed per-item execution evidence; unknown catalogs remain unverified, and raw rejected template counts do not establish a usable surface.

When profile evaluation is enabled, `validate` also emits `*-profile-summary.json` for dashboards and CI systems that only need the compatibility rollup.

## Known Product Limitation

The main transport gap in the public CLI is still `discover` for STDIO targets. The command returns a clear not-supported error instead of crashing, but process-backed capability discovery has not been implemented yet.

The local MCP wrapper accepts remote endpoints by default. Agent-triggered local STDIO commands require the operator to restart the wrapper with explicit local-execution authority in an isolated environment.

The 3.1.0 wrapper adds bounded aggregate admission, exact-target credential aliases and expiring, single-use operator contexts. Health and JSON discovery return native typed results rather than requiring console-text parsing. Optional durable storage uses a private single-operator root: all clients admitted to that instance share access, while opaque IDs, expiry and integrity checks constrain artifact lookup. Different client trust boundaries require separate instances and roots. See the [wrapper setup and limits](../mcpval-mcp/README.md).

Target memory, buffer-overflow and resource-exhaustion qualification require an operator-owned observer or isolated harness that is not supplied by generic load measurement; selecting these additional comprehensive requirements fails closed. Validator allocation budgets and diagnostic timing workloads are documented in [BenchmarkBaseline.md](BenchmarkBaseline.md). Schema-catalog timing remains variable in the measured shared-host runs; allocation guards are not universal latency guarantees.

Application admission plus raw/SDK connect-time DNS and exact-origin enforcement are active, including rebinding checks, direct approved-address connections, disabled ambient proxies, and disabled automatic redirects. Network-enforced egress remains required before a hosted multi-tenant deployment is claimed.

Authentication assurance resolves typed environment `SecretRef` credentials transiently, validates protected-resource metadata and canonical resource indicators, discovers RFC 8414/OIDC authorization-server metadata, and checks exact issuer binding, HTTPS authorization/token endpoints, PKCE S256, invalid-token status, scope challenges, wrong-audience rejection, query-token placement, and token-passthrough indicators. Redirect/state and registration-flow certificates remain open.
