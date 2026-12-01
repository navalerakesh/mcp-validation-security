# Official Conformance And Extensions

MCP Validator treats official conformance, MCP core validation, and extension readiness as separate typed evidence lanes. External or optional evidence never earns unrelated pass credit or changes a neutral assessment outside its applicability.

## Official Conformance Import

Use `validate --conformance-results <wrapper.json>` with a document conforming to [`Schemas/mcpval-official-conformance-evidence.schema.json`](Schemas/mcpval-official-conformance-evidence.schema.json).

Generate the wrapper with the isolated repository companion:

```bash
node scripts/run-official-conformance.mjs \
  --url https://provider.example.com/mcp \
  --output /secure/path/official-conformance.json \
  --results-dir /secure/path/official-results

dotnet run --project Mcp.Benchmark.CLI -- validate \
  --server https://provider.example.com/mcp \
  --assurance inventory \
  --conformance-results /secure/path/official-conformance.json
```

Ordinary native validation and dry runs never execute the companion. Explicit `validate --collect-conformance` opts into the adapted path described below. The companion downloads the exact pinned npm tarball into an isolated temporary directory, verifies the tarball and requirement-set SHA-256 values before execution, installs the exact committed transitive dependency lock with lifecycle scripts disabled, strips ambient credentials, bounds per-scenario and whole-run time, rejects stale result directories, and writes the wrapper atomically. Use it only against a target you own or are explicitly authorized to test.

The original v1 companion has no credential-forwarding option. Native CLI authentication does not authenticate that independent execution. Authenticated collection uses the separately attributed adapter below. Unknown or duplicate companion arguments are rejected before download or execution, not silently ignored. Do not disable target authentication, inject credentials through a proxy, or relabel adapted execution as untouched upstream output.

The pinned suite includes fixture-dependent operations, such as calls to specifically named text/image test tools, alongside general protocol checks. A normal business-tool catalog need not contain those fixtures. Distinguish an unavailable test prerequisite from a demonstrated normative violation; neither earns pass credit. The owned reference receipt qualifies its adapted deployment, not arbitrary authenticated targets. Any future fixture-mapped runner requires separately reviewed provenance and requirement applicability.

Comprehensive identity admission is also contract-specific. Existing `1.1.0` caller-assertion substitution and opt-in `1.2.0` authenticated-principal substitution are distinct signed challenge models; neither establishes delegated identity. Do not add fictional caller fields to a server or synthesize observer evidence. See the [identity challenge models](AuthenticationCoverage.md#signed-identity-challenge-models) for required paired controls and independent observations. Native authenticated inventory remains useful without claiming this stronger acceptance.

The current trusted pin is:

| Input | Pinned value |
| --- | --- |
| Package | `@modelcontextprotocol/conformance@0.2.0-alpha.12` |
| Source commit | `f44482ba17df816d3176962a11cdf36aec9bda00` |
| Package SHA-256 | `6cd489231fe6a90de07ce940b1945ffef7d11063d17558b0a4c12a00f0e6f41f` |
| Requirement set | `2026-07-28` |
| Requirement-set SHA-256 | `ae2f4f6210fd729e2e318edd5bbfa31a43cee0bc608e48052fa26dbf1d939b57` |

The machine-readable pin is owned by `Mcp.Benchmark.Core/Resources/official-conformance-pin.json`; .NET verification and the companion consume that same manifest. The wrapper supplies provenance that the official per-scenario `checks.json` format does not carry itself. Every scenario embeds the exact bounded `checks.json` bytes as base64 and records their raw SHA-256. The importer verifies those bytes before parsing them and rejects malformed contracts, unsupported document majors, duplicate scenario IDs, invalid hashes, tampered payloads, target mismatches, protocol mismatches, configured bounds violations, and missing, unexpected, or misclassified frozen scenarios. A completed `2026-07-28` server run must contain all 37 required and 13 not-scored server scenarios.

Parameterized checks may repeat their original check ID. Import preserves each occurrence with its zero-based `sourceIndex`; evidence, claims and conflict decisions retain distinct occurrence identities without changing raw bytes. Canonical loading rejects out-of-range indices and identities that collide either as evidence IDs or projected claim IDs. Legacy index-free evidence remains readable when unambiguous.

The pinned runner's `untestable` marker on failure/warning checks means a prerequisite was missing, not that the target exercised and violated the requirement. Raw status/counts remain visible, while required prerequisite debt prevents acceptance. Contradictory status/applicability/prerequisite metadata is rejected on canonical loading. The specifically verified JSON-only optional-SSE INFO case is not-applicable, without success credit; other informational evidence is not silently promoted.

An unknown future runner or requirement-set pin remains `Unverified` and receives no pass credit. A non-completed run remains `Incomplete`. If an official success contradicts a native review/reject decision with the same stable rule/check ID, the report records category `EvidenceConflict` with gate `ReviewRequired`; neither source silently overrides the other.

Raw official `details`, `metadata`, and `errorMessage` values are not copied into canonical results. Reports retain structured status, specification references, an error-presence marker, and an error-detail digest. The audit manifest binds the exact imported wrapper bytes.

## Explicit Adapted Collection

### Supported execution and import paths

| Path | Invocation | Credentials and authority |
| --- | --- | --- |
| Native-only assessment | `validate` without either conformance option | Native credentials apply only to native requests; no Node process or package download |
| Original v1 companion | `node scripts/run-official-conformance.mjs --url <target> --output <evidence>` | Credential-free pinned upstream execution; native tokens are not forwarded |
| Adapted v2 collection | `validate --collect-conformance <operator-config.json>` | Explicit per-scenario credential intentions, registered adapter identity and pinned `2026-07-28` HTTP requirements |
| Saved evidence import | `validate --conformance-results <evidence>` | Original v1 or registered adapted v2 provenance retained; import does not collect missing observations |
| Offline planning | `validate ... --dry-run` | No Node execution or target requests; admission is not proof of runtime, fixtures or complete feasibility |

Collection and import options are mutually exclusive. Automatic collection rejects restricted native selections/custom inputs and disabled tool/resource/prompt operation flags rather than expanding their authority. The adapter accepts exact canonical HTTP(S) targets without query strings or fragments, not STDIO. Node 24.19.0 qualifies the raw HTTP hooks; other runtime and custom-CA restrictions are listed in the [adapter contract](../scripts/conformance-adapter/README.md).

The shipped collector cannot complete its required DNS scenario for a remote target: that scenario requires credential-free loopback Host/Origin controls. Providing a token or adding other fixtures does not remove this limitation. Partial diagnostics remain useful, but do not establish completed comprehensive conformance. Never substitute a loopback proxy for the identity of the original remote target.

`validate --collect-conformance <operator-config.json>` requests a separate, pinned external execution before native validation. It is mutually exclusive with `--conformance-results`, requires an explicit output directory and admitted active mode, and never runs from ordinary validation or a dry run. See the [CLI workflow](../Mcp.Benchmark.CLI/README.md#opt-in-external-collection) and [adapter configuration and limitations](../scripts/conformance-adapter/README.md).

The integration verifies packaged code, manifest, dependency lock and original pin against embedded trust before starting a private runtime snapshot. Package setup and Node execution are opt-in; Node is not a prerequisite for native-only CLI use. The collector and native validation share the invocation deadline and total target-request budget, with separate observed counters and at least one reserved native attempt.

Adapted wrappers use document version `2.0.0` and explicitly record adapter identity, code/manifest/lock digests, reserved validation ID, per-scenario authentication intentions, limits and observed costs. The original runner and requirement identities remain unchanged. Only registered adapter hashes can earn verified provenance; an unknown adaptation cannot borrow the original runner's trust. Canonical artifacts retain compact adapted provenance without duplicating the upstream implementation descriptions.

Adapter `1.0.3` replaces the vulnerable locked `cross-spawn` dependency with
7.1.2 while preserving the original pinned runner and requirement inventory.
Its exact manifest/lock tuple is separately registered. Historical 1.0.1/1.0.2
artifacts keep their recorded provenance; combining the new revision with an
old dependency hash is unverified and earns no verified credit.

Blocked scenarios distinguish `notStarted` from `partial`. An unstarted scenario cannot contain official checks. A partial scenario may retain safe original checks and a separate admission-debt record; it cannot establish completed-run credit. The adapter does not invent official check records for work it did not execute. Missing prerequisites remain evidence debt, not automatic normative inapplicability.

The adapter's readiness output inventories pinned implementation requirements without contacting the target. It is not a complete automatic applicability decision for arbitrary business catalogs. Native restricted selections/custom inputs cannot currently be combined with automatic collection: the external suite has its own active scope and must not silently broaden the native selection.

Use the documented qualified runtime and request paths. Unsupported runtime/transport paths, unavailable credentials, or incomplete collection remain explicit. A configured credential is not proof of authorization, and known-secret reflection checks do not claim detection of every possible encoding or unknown secret.

## Extension Applicability

Modern `server/discover` populates extension IDs and bounded known settings. Packs resolve through the existing validation pack registry when an extension is advertised or explicitly selected. IDs use ordinal matching.

Every extension assessment records:

- extension ID and lifecycle stage;
- immutable specification revision and SHA-256;
- separate verdict and evidence coverage;
- structured findings excluded from aggregate core scoring.

Experimental extensions are observation-only. Beta extensions remain Preview and non-blocking. Stable extensions can produce a separate reject verdict when their own specification fails. Promotion to core requires a dated core revision; configuration cannot promote Beta evidence into core conformance.

## MCP Apps

MCP Apps uses extension ID `io.modelcontextprotocol/ui`, Stable revision `2026-01-26`.

Safe mode validates extension MIME settings, typed `_meta.ui.resourceUri` and visibility, deprecated metadata, `ui://` linkage, fallback descriptions, and already observed resource MIME types.

Standard/elevated mode reads only explicitly linked UI resources through the governed MCP transport. Analysis is bounded and uses AngleSharp for HTML5 parsing. It verifies URI/MIME/content representation, records content SHA-256, validates CSP origins with structured URI parsing, inventories camera/microphone/geolocation/clipboard requests, compares static external references with declared CSP origins, and detects dangerous schemes, nested-frame exposure, and executable object content.

Pack revision `2026-11-28.1` also requires `TestResourceReading` and honors exact resource selections. Excluded reads remain incomplete evidence; they do not become target protocol findings.

The validator never renders Apps HTML. It does not claim host sandboxing, CSP headers, Permission Policy, postMessage validation, approval prompts, visibility filtering, or teardown behavior.

## MCP Skills Preview

Skills uses extension ID `io.modelcontextprotocol/skills` and remains Beta.

Passive analysis calls bounded paginated `skills/list` and validates result/cache metadata, skill URI/frontmatter identity, complete or dynamic manifests, SHA-256 syntax, byte sizes, in-root membership, per-skill limits, duplicates, name collisions, and risk-bearing frontmatter. Dynamic manifests and collisions remain review evidence.

Pack revision `2026-11-28.1` requires `TestResourceDiscovery` for passive listing. Content reads additionally require `TestResourceReading`; an advertised extension cannot override disabled resource collection.

SKILL.md content reads require both standard/elevated mode and explicit `--extension io.modelcontextprotocol/skills`. The validator reads at most 16 content-bound SKILL.md documents, verifies manifest size/digest, parses bounded YAML frontmatter with YamlDotNet, compares it field-for-field with the catalog entry, and checks verified instruction text for prompt-injection, secret-request, and code-execution risk.

The validator never executes scripts or skill instructions and never treats digests as a trust anchor. Server-only validation does not prove host approval, activation, origin tagging, cache isolation, content-bound reapproval, or cross-server read enforcement behavior.
