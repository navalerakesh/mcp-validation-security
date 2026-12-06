# Schema Compatibility And Migration

Rule catalog revision `2026-12-05.1` records protocol lifecycle guidance as
explicit non-applicable notes with a dated source. The guidance remains in the
claim ledger without earning conformance credit or becoming a target violation.
An explicit `notApplicable` observation is projected as non-applicable only when
the finding is a note; coverage debt and observed failures retain their existing
precedence. Historical unspecified findings are not retroactively reclassified. And Migration

MCP Validator public JSON artifacts identify both `documentType` and `documentSchemaVersion`. Consumers must validate both values before reading an artifact.

The 3.3.1 candidate adds optional
`measurements.performanceTesting.readWorkload.effectiveTransportConcurrency`
within the existing result contract. It records the admitted client transport
limit, not measured server overlap; absent historical values remain unknown.
Discovery JSON additionally retains input/output schemas, annotations and typed
metadata availability. Neither addition changes canonical assurance rules.

The CLI and npm wrapper release family is `3.x`; this is distinct from individual artifact schema versions. Release `3.0.0` emits assurance-result `3.8.0` and retains the explicit historical `2.x` reader. Upgrade automation for nullable unmeasured values, stricter configuration/evidence admission and per-run artifact directories before adopting the new release. Published `2.0.1` packages and their tag are immutable historical inputs, not identifiers for these later local changes.

## Upgrading To 3.0

> **Breaking changes:** Upgrade the CLI, local MCP wrapper and artifact consumers together. Reading an older saved result does not make an older CLI compatible with the new wrapper.

| Boundary | Required migration |
| --- | --- |
| CLI and wrapper | Use stable releases from the same major family. The wrapper rejects older/future majors, prereleases and malformed CLI version responses before launching a target command. |
| Default assessment | `validate` defaults to comprehensive assurance, while the execution mode remains Safe. Use explicit `--assurance inventory` for discovery; comprehensive requires admitted standard/elevated execution, pinned official conformance evidence and signed identity-baseline inputs. See [comprehensive admission](../Mcp.Benchmark.CLI/README.md#comprehensive-admission). |
| Measurements and catalogs | Treat null or absent measurements/identities as unknown, not zero or successful evidence. Validate `documentType` and `documentSchemaVersion`; do not infer the artifact schema from the package version. |
| Configuration and replay | Correct unknown/duplicate configuration fields and missing input files. Public saved configurations redact execution arguments and client-reply rounds; they are not executable substitutes for the original private configuration. |
| Artifact locations | Follow returned paths into the per-run directory beneath `--output`. Do not assume flat files or consume `.pending-*` staging directories. |
| Automation decisions | Gate on the selected policy and recommended exit, not a global score, a client-compatibility label, or the number of diagnostic SARIF/JUnit results. Incomplete evidence remains distinct from failure and success. |

Existing supported assurance-result `2.x` files remain readable through the explicit legacy path; that does not add evidence or rewrite original artifacts. V1 score/trust results and unsupported future major schemas remain rejected.

## Contract Revision History

Unreleased rule catalog `2026-12-02.2` adds the operator-policy tool
positive-operation failure finding. A producer-owned policy rejection with an
explicit observed failure may project a violated operational objective.
Severity alone, an unobserved reject flag and heuristic findings cannot confer
that outcome or specification authority. Historical reports are not
re-evaluated to manufacture this newer attribution.

Unreleased observed-surface scenario revision `2026-12-02.1` records corrected
unavailable-evidence interpretation for resource/prompt enumeration,
authentication and error-handling probes. A rejected first page does not
establish a malformed catalog. Known local budget denial, transient failure
and authentication requirements do not establish an error-handling violation;
an unobserved injected interruption does not prove recovery. Earlier artifacts
retain their original outcomes; re-rendering does not repair historical evidence.

The unreleased `3.9.0` contract also permits optional
`measurements.toolValidation.toolResults[].resultAssertion`, using the existing
coverage shape. The `operator-result-assertions` scenario pack projects the
same observation into canonical coverage and provenance, interpreted as an
operator-policy objective in operations, not a protocol requirement.
Private assertion pointer/expected values are omitted from persisted configs.
Assertion probe provenance retains only allowlisted correlation, method,
transport, authentication and outcome facts. Transport diagnostic reasons and
arbitrary probe metadata are omitted before hashing and again during canonical
cloning, including nested assertion records. Evidence IDs use the same redacted
projection as persisted contexts.
Scenarios without assertions retain their prior input-plan digest shape.
The argument-only library capture helper rejects asserted scenarios rather than
discarding the check; use `ToolScenarioInputs.CaptureScenarios` for the full plan.
Changed assertions change material scope; removing a check cannot resolve an
old failure through an incomparable baseline.

The same unreleased contract adds optional `policyDecision.blockingClaimIds`.
The policy evaluator records the exact unsuppressed blocking claim identities,
including regression claims. Missing/null means historical attribution was not
recorded; renderers do not re-evaluate old policy or infer IDs from reason text.
An empty list does not imply success: configuration/comparison/integrity signals
need not refer to a claim. Use `passed`, `reasons` and the recommended exit too.
HTML, Markdown and wrapper summaries prioritize recorded blockers without
changing evidence authority or the independent assurance outcomes.

An opted-in incomplete result assertion now blocks balanced/strict policy on a
first run, with existing policy exit `1` and a typed incomplete assertion claim.
Completed mismatches also block policy but remain violated claims. Advisory,
explicit suppressions and regression-only semantics are unchanged. Existing
scenarios without assertions and historical artifact reading are unaffected.

Unreleased assurance-result `3.9.0` includes optional
`assurance.assessments.nativeAssessment` and `run.nativeScopeInventory`.
Native contract `mcpval.native-selected-scope` / `1.0.0` records required,
observed, missing and excluded scopes with exact evidence references.
Absence is not a successful native assessment. The `native` profile is
non-issuing and never changes the meaning of full official core conformance.
Command manifest `1.1.0` adds typed assurance-profile capabilities. Audit `2.7.0`
and client-profile summary `2.2.0` add optional native status/revision; model
advisory schema `2.2.0` permits the new profile without promoting advisory output.

Previously inert non-default `TestExecution` controls now fail before target
execution instead of silently ignoring operator intent: fail-fast mode,
randomization, include/exclude category lists, custom filters, progress
suppression, UI snapshots and the legacy environment dictionary. Use typed
category flags, exact operation selections, CLI output options and the supported
`server.Environment` boundary. The legacy timeout field is only a mirror of
declared server/execution timeout settings, not an independent deadline.
Private legacy environment values are removed from saved configuration/results.

The `3.9.0` repair also records optional producer-owned `requirement` and
`requirementRevision` on protocol violations and structured findings, plus
`observedOutcome` on findings. Assurance requirement level `unspecified` means
the recorded producer evidence does not establish a normative level. Severity
and enforcement policy cannot manufacture MUST/SHOULD, an observed violation
or positive evidence. Historical absent attribution stays unestablished.
Policy/rule revision `2026-12-01.2` identifies this change. See the
[source review and attribution limits](Design/V2AssuranceArchitecture.md).

Assurance profile and rule catalog revision `2026-12-01.1` identify the exact
claim/evidence identity and observation-preserving reduction contract. New
identities use versioned digests of exact components, not lowercased or lossy
punctuation-normalized names. Outcome changes do not change obligation identity.
Duplicate observations retain their evidence references and explicit conflict
metadata rather than silently selecting the first result. Exact component
suppression matching is case-sensitive. Reconciliation retains every matching
native failure reference; no previous artifact is rewritten to these semantics.

Apps/Skills pack revision `2026-12-01.1` distinguishes unavailable reads,
authentication, local admission, client-input requests and parser limits from
observed content violations. Digest mismatch requires obtained content bytes.
Parser limits retain incomplete evidence rather than declaring a specification
failure. Actual malformed responses remain separately identified content errors.

Assurance-result `3.9.0` adds the optional run `assessmentScopeSha256` and baseline
`notObservedClaimIds`, `isComparable` and `incompatibilityReason`. New comparisons require recorded matching target, protocol
and material assessment scope identities. Historical results without that scope
identity remain renderable but cannot establish a comparable regression baseline.
An incompatible comparison explicitly blocks policy instead of aborting artifact
publication; its default counters/statuses are not comparative evidence.
Changing credentials, report destination or planning-only state does not change
the material scope digest; effective category settings, explicit inputs,
extensions, calibration profile and effective collection limits/retries do.
Digests do not expose the original inputs. Profile/revision mismatches are also
recorded as incompatible without discarding newly collected partial artifacts.
Disappeared non-success claims remain unobserved, not resolved; only explicit
successful/inapplicable current observations can close their prior IDs.

Audit manifest `2.6.0` adds optional `conformanceCollection.feasibility`, bound to the embedded adapter manifest hash. `canCompleteRequiredCollection: false` means a known required structural blocker; null means completion has not been established, not that it is possible or successful. Planning never contacts the target or proves credentials, runtime or fixtures. Historical absent feasibility remains unknown. Comprehensive/provider collection with known required blockers now fails before package setup; explicitly selected inventory/CI diagnostics can retain partial evidence without changing their assessment rules.

The same revision adds optional `preparationErrors` to dry-run plans/audits. These describe known execution prerequisites using the existing comprehensive admission checks. A valid plan and exit zero mean planning succeeded, not that the selected assessment can execute or pass. Missing historical preparation data remains unknown; an empty list does not establish live credential, fixture or observer availability.

Original official-conformance wrappers remain `1.x`. Explicit adapted execution uses wrapper `2.0.0`, with separately registered code/manifest/dependency identities, reserved run binding, authentication intentions, and typed `notStarted`/`partial` debt. Original and adapted execution cannot be relabeled interchangeably. Canonical results retain compact adapter provenance; large upstream prerequisite descriptions remain in the collection/readiness artifact. Unknown adaptation identities and incomplete runs receive no completed-run credit.

Controlled identity contract/evidence `1.2.0` is an explicit opt-in for `authenticatedPrincipal` identity roles and `authenticatedPrincipalSubstitution` challenges. Existing producers still default to `1.1.0`; neither new value is admitted under `1.0.0` or `1.1.0`. The new paired challenge changes the authenticated/effective principal while preserving object and arguments, and requires the same independent signed predicates, prior positive control, run/route binding and freshness checks. Readers must support identity revision `1.2.0` before consuming these assessments. Delegation is not inferred from this model.

Rule catalog revision `2026-11-28.1` identifies the operation-selection and non-response evidence corrections. Local policy denial cannot satisfy sanitization or attack-defense evidence. Existing saved artifacts retain their recorded rules and outcomes; no historical result is upgraded by reading it with the new implementation.

`LoadTestDurationSeconds` is now nullable: omitted/null selects the existing bounded count-based catalog probe; explicit integer values from 1 through 3600 select bounded duration-based measurement. **Execution compatibility change:** a stored configuration that explicitly contains the former default `60` now requests a real 60-second interval. Remove the field or use null when count-based behavior is intended. Other execution limits remain authoritative, and interrupted intervals do not become successful duration measurements.

Invocation selection now enforces existing `SpecificTools`, `SpecificPrompts`, and `SpecificResources` settings as exact execution boundaries while retaining catalog inspection. Nonempty tool/prompt custom-scenario lists are explicit-only selections; unselected discovered operations no longer receive generated invocation attempts. Restricted raw envelopes and attempts to change explicit arguments are blocked at dispatch. This changes execution behavior, not the assurance-result shape; historical saved evidence is not reinterpreted as having used these restrictions.

Audit manifest `2.5.0` records restricted invocation methods, exact selected identities, explicit-input-only mode, and a canonical input-plan digest without argument values. Provider execution-plan digests now also bind these restrictions, without binding planning-only flags or report destinations. Regenerate authorization/harness evidence for changed plans; an earlier plan signature does not authorize a different selection or private input plan. Catalog binding remains an execution prerequisite, not a claim made by offline planning.

Apps and Skills pack revision `2026-11-28.1` honors resource category admission for extension-derived traffic. Blocked or unselected reads retain missing evidence instead of a target protocol failure. Skills content still requires explicit extension selection. The unchanged passive Apps metadata scenario retains its earlier scenario revision.

Comprehensive policy, rule catalog and observed-surface revision `2026-11-24.2` close the full-review prompt-content and scenario-ownership gaps. Completed prompts must satisfy the concrete dated `GetPromptResult` definition; the broader response union is insufficient. Schema failures remain distinct from unavailable schema processing. Planned/category scope ownership is reserved across the entire run, and conflicting composite child coverage loses positive credit. Result schema `3.8.0` is unchanged; recorded historical artifacts are not rewritten.

Conflicting child declarations retain both original outcomes, reasons, source pack/scenario identities and revisions in existing canonical `scenario-coverage-conflict` observations. These observations are explicitly non-credit-bearing and attributed to the validator framework; the ambiguous coverage identity remains blocked. Canonical cloning preserves the diagnostic evidence rather than erasing a previously recorded failure. The owning claim projector links matching layer/scope conflict observations to coverage and extension-assessment evidence references; renderers preserve those links without reinterpreting the conflict.

The functional continuation adds optional prompt `CustomScenarios` using the existing bounded client-input round shape. Public clones omit prompt arguments and reply rounds. Optional relay assessments retain only admitted two-boundary contracts, bounded observations, check outcomes, source/key digests and recorded assessment time in the controlled-application lane. An operator must import signed relay evidence explicitly through the existing pack registry; there is no default topology discovery or new live-probing permission.

Optional operational `catalogPayloadCharactersReserved` and `catalogPayloadCharacterLimit` disclose native catalog work admitted under the shared run limit. Missing historical values remain unrecorded. Execution plans and audit `2.4.0` retain the total-run deadline, catalog limit and stage request-demand estimate; unknown expansion is null, never the configured hard limit disguised as an estimate. Provider execution-plan digests bind the new limits. CLI help now uses the execution command tree, so it no longer hides supported options behind a separate abbreviated definition.

Recorded catalog measurements must be a complete numeric pair, nonnegative reserved work no greater than the positive admitted limit, within the published maximum. Both omitted/null remain unknown. Saved-result admission rejects contradictory values and ambiguous aliases before rendering; direct in-memory rendering labels invalid measurements rather than disguising them as historical absence.

Assurance-result `3.8.0` adds nullable `discoveredResourceUris` and `discoveredPromptNames` catalogs captured before individual content execution. Null or historical omission means unknown inventory, not an empty catalog. Completed catalog evidence and exact matching per-item results are required for passing observed-surface coverage; configured reads/retrievals also require successful execution. Known failures, authentication requirements, cancellation and unavailable evidence retain their distinct outcomes. Resource `input_required` and prompt requests without an exact admitted reply plan remain incomplete. Explicit prompt plans now reuse the bounded synthetic continuation engine; HTTP 400 to generated arguments is still not successful prompt execution. Its initial catalog milestone used revision `2026-11-24.1`; the review repairs above advance the policy/catalog/pack to `2026-11-24.2`. Summary counts include observed resource/prompt outcomes rather than omitting them.

The earlier synthetic-client-input milestone uses rule catalog `2026-11-23.2`. Retained signed identity baseline evidence is reverified against its run, target and recorded assessment clock before saved-result admission or redacted cloning; invalid envelope data is not persisted. Canonical official-check identities must be unique before projection, including legacy names that normalize to the same claim ID. A missing-prerequisite marker is valid only on applicable failure/warning checks. These checks reject malformed or ambiguous evidence rather than rewriting historical input bytes.

Comprehensive acceptance uses exact covered/applicable counts and retains failed or incomplete core/tool coverage obligations; rounded presentation ratios cannot erase evidence debt. Policy `2026-11-23.1` admits one bounded explicit positive argument object per tool through existing `CustomScenarios`. Expected-result patterns, expected errors and unavailable arguments remain rejected. Published 3.3.0 also rejects custom performance scenarios. The post-3.3.0 candidate supports one named read workload referencing an existing tool scenario and its required scalar assertion, with bounded counts, warm-up and a deadline; it does not admit arbitrary workload parameters. Argument availability never grants execution authority.

Candidate results add optional `performanceTesting.readWorkload` evidence and
the versioned `scenario-pack/read-workload` obligation. Existing `loadTesting`
metrics describe the measured population; warm-up metrics are separate.
Missing/incomplete selected workload evidence cannot disappear into advisory
catalog coverage. Older saved results without this optional field keep their
original catalog meaning.

Assurance-result `3.6.0` identifies the explicit-input persistence contract: public configuration clones retain selected tool names but replace argument objects with null and omit expected-result text. Null means unavailable/redacted, not empty arguments, and cannot be used for execution. Private run capture preserves admitted runtime arguments separately. Earlier result versions remain readable; original artifacts are not rewritten. The configuration schema allows the explicit null state, but execution admission rejects it. Ordinary HTTP responses must match the captured request ID before success or session state is accepted; raw malformed probes retain their separate evidence path.

Assurance-result `3.7.0` and comprehensive policy/catalog `2026-11-23.2` add explicit finite `ClientInputRounds` to tool scenario configuration. Captured arguments and rounds share the aggregate input budget; public clones omit rounds and opaque request state. The generated configuration schema follows the existing parser metadata. No new command or adapter-specific decision path is introduced.

The governing continuation contract is MCP [2026-07-28 multi round-trip requests](https://modelcontextprotocol.io/specification/2026-07-28/basic/patterns/mrtr), reviewed 2026-11-23, with embedded protocol schema SHA-256 `e8c8ae56f7dd8eab465fb2740db54042761c4f9e0e19b23b98504cec27f4c91d`. Supplied request/response maps are validated against that schema and matched exactly before continuation. This supports explicit tool and prompt fixtures, not general interactive clients, resource continuation or legacy callbacks.

Relay semantic scenario/claim identity binds the admitted scenario ID, policy revision and contract revision, not run IDs, clocks, outcomes or signature intervals. Fresh equivalent failures therefore remain comparable; evidence/source/key digests and execution-time validity remain independently retained and checked. Changing an obligation's meaning requires a new scenario ID or policy/contract revision.

`config-schema --commands` emits `mcpval.command-manifest` `1.0.0` against [its published schema](Schemas/mcpval-command-manifest.schema.json). Root-only options are in `rootOptions`; each command lists its own options plus recursive inherited options. In particular, root `--version` is not advertised as a subcommand option. The executable parser remains authoritative and secret defaults are never exported.

Verified unscored official coverage preserves its optional requirement level instead of becoming a policy requirement through duplicate coverage projection. Comprehensive policy keeps unscored external and unselected extension failures visible but nonblocking; selected extension failures, required official failures, unknown coverage identities and execution-integrity failures retain enforcement. Other assurance profiles keep their existing policy behavior. Original artifacts and observed outcomes are not rewritten.

Request-budget accounting applies at the admitted outbound dispatch boundary. STDIO counts its implicit initialized notification as an outbound protocol message; unavailable processes, pre-dispatch cancellation and policy rejection do not consume a message slot. Governed HTTP records request/latency telemetry only after policy and budget admission. Actual dispatch failures and response-limit rejection retain their existing failure semantics. Historical metric values are not rewritten; these counters do not establish total process memory, target capacity or whole-job deadlines.

Schema versions use semantic versioning:

- Patch releases clarify schemas without changing accepted document shapes.
- Minor releases may add optional properties or enum members. Consumers must ignore unknown properties and handle unknown non-gating enum values explicitly.
- Major releases may remove, rename, or change required properties and require a consumer migration.

The validator supports well-formed artifact versions with the current major version. Assurance-result schema `3.x` additionally has an explicit legacy `2.x` read path; this exception does not apply to other artifact types. Unknown document types, malformed versions, V1 score/trust results and unsupported future major versions are rejected by `ArtifactContracts.IsCompatible`.

Published schemas are under `docs/Schemas`. A major schema release must add migration notes and retain a rejection fixture for incompatible artifacts. V1 score/trust/verdict artifacts cannot be converted losslessly into V2 claims and certificate evidence, so the runtime does not provide a compatibility converter.

Audit manifests hash the final bytes of every subject artifact listed in `artifactPaths`. The manifest does not list or hash itself, avoiding a recursive self-digest contract. Signed validation attestations independently bind the canonical result bytes to an ECDSA P-256 public key.

Assurance-result schema `2.0.0` uses document type `mcpval.assurance-result`. It requires typed claims, independent assessments, evidence summary, certificate eligibility, and a V2 policy decision. It removes serialized global score, L1-L5 trust, baseline verdict, and generic overall status fields. Baselines must use the same assurance profile and profile revision.

Assurance-result `2.1.0` adds optional catalog-enumeration evidence and tool-schema inspection outcomes. Existing `2.0.0` artifacts remain readable; missing new fields are unavailable evidence, not completed inspection. Raw observed entries, recovered entries, rejected entries, page attempts, parsed/rejected pages, payload characters and termination remain distinct. Raw observed counts are not total-catalog estimates when enumeration is incomplete. Dictionaries of opaque cursor values are not persisted.

Assurance-result `2.2.0` adds optional `measurements.protocolCompliance.optionalCapabilityObservations`. Entries identify the capability, method, declaration, probe invocation, nullable support, response classification and optional HTTP status. Optional `preparationMethod` attributes catalog-preparation failures without claiming the completion method was dispatched. `attempted` means the method probe was invoked, not that a receiver observed it: local admission may block dispatch. Missing observations or nullable support are not pass credit. The schema rejects unknown classifications, success without invocation/support, success with a non-2xx HTTP status, and support claims inconsistent with method-error evidence. Existing `2.0.0` and `2.1.0` artifacts remain readable.

Outcome taxonomy `1.1.0` appends `policyBlocked` to the probe classification vocabulary without renumbering existing values and maps it to canonical `blocked`. Explicit operation, target and budget denial is distinct from authentication-required or unavailable transport evidence. Consumers must not infer target noncompliance from local denial. This does not claim that every legacy measurement already carries the complete obligation ledger; that recovery work remains tracked separately.

Assurance-result `2.3.0` persists individual extension `coverage` declarations, including planned-but-unstarted obligations, separately from core coverage. Resolved scenario inventory is captured before category execution; interrupted execution and failed planning retain unavailable/cancelled obligations without pass credit. Earlier artifacts without individual extension coverage remain readable but do not establish that the newer obligation inventory was captured. Coverage vocabularies accept the defined string and numeric enum encodings, not arbitrary values.

Post-run policy and provider interpretation use recorded completion time, falling back to recorded start time for unfinished results. Pre-execution authorization admission still uses the live clock. Saved-result loading requires a well-formed, explicitly zoned `startTime` and, when present, `endTime`; absent, timezone-free or ambiguous timestamp aliases fail local usage validation instead of receiving the replay machine's current time. Do not repair old artifacts by inventing timestamps: recover the original trusted timestamp or preserve the input as unavailable evidence. Historical interpretation is not a new authorization grant.

Explicit validation output now publishes one per-run directory under `--output`. Markdown, HTML, canonical JSON, SARIF, JUnit, optional companions/attestation and the audit manifest are staged together, then become visible at one directory-rename boundary. Audit subjects remain sibling filenames and bind the final bytes. Use returned artifact paths or recurse into the per-run directory instead of assuming flat files directly under the output root. `.pending-*` directories are not committed bundles; graceful failures remove owned staging, but process crash/power loss and hostile filesystem races are not claimed covered. Already-finalized cancellation/error evidence gets a separate 30-second publication budget without resuming target execution.

The MCP wrapper reads a single committed bundle or a legacy flat result, ignores staging directories, rejects ambiguous/missing successful captures, and bounds artifact bytes using its existing CLI-output limit. These failures are local runtime-integrity errors, not target noncompliance.

Assurance-result `3.0.0` is a breaking numeric-shape change within the typed assurance document model: unmeasured operational percentiles/rates and target CPU/memory/network fields are nullable instead of fabricated zeroes. Bounded percentile windows carry observed/retained/discarded/rejected counts and `mostRecent` strategy. Actual local resource observations are explicitly validator-process scoped, including concurrent activity, not target-server telemetry. Consumers must handle null as unavailable, not zero or pass.

Assurance-result `3.1.0` adds optional `run.terminationOutcome`: `succeeded` means execution completed, not that the target satisfied assurance. `inconclusive`, `cancelled` and `error` retain partial execution, cancellation and validator failure separately. Null or omission means termination was not recorded, including historical artifacts; it never becomes a success recommendation. The existing outcome numeric encodings 2, 6, 10 and 11 are also accepted. Ambiguous aliases, unsupported outcomes and noncanonical enum strings are rejected with sanitized usage errors. No generic score, trust or aggregate verdict field is reintroduced.

Run termination survives redacted cloning and canonical JSON round trips. Returned framework-error claims cannot earn execution-completion credit. Known failures retain their nonzero exit; otherwise unknown/partial termination maps to incomplete exit `2`, cancellation to `124`, and recorded validator error to runtime-integrity exit `70`, subject to the existing target-unavailability precedence. A completed Safe inventory run can retain incomplete assurance without becoming an interrupted execution.

Assurance-result `3.2.0` adds optional `measurements.scenarios[].controlledState` and appends `controlledApplication` to claim dimensions, baseline claim dimensions, and observation/coverage lanes. The assessment retains nullable `admittedContract` and `recordedEvidence`, a recorded `assessedAt`, and separate overall, state, application, audit, and cleanup outcomes. Defined controlled-state enum values accept their camel-case strings or existing numeric encodings; unknown values are not accepted. Existing `2.x`, `3.0.0`, and `3.1.0` artifacts remain readable. An absent assessment, contract, evidence record, clock, or predicate result does not establish success.

Assurance-result `3.3.0` adds optional `run.operationalMetrics.requestFailures`. Missing/null means attribution was not recorded; an empty array means the completed collector recorded no failures. Each bucket has a normalized HTTP method (or `OTHER`), nullable HTTP status, typed failure kind and positive count. The finite vocabulary allows at most 5,040 distinct buckets; no URLs, headers, bodies, arbitrary RPC method names or exception messages are retained. Saved-result admission enforces valid shapes, unique bucket keys and reconciliation to `requestsFailed`. Canonical cloning isolates valid entries and removes invalid attribution without removing the aggregate failure count. Declared and streamed response-size rejection count one failure, while a non-success HTTP status remains its primary classification. Request cancellation does not imply server failure or permission to retry.

These are transport-attempt statistics, not a conformance verdict or a complete per-request audit. In [MCP 2025-06-18 Streamable HTTP](https://modelcontextprotocol.io/specification/2025-06-18/basic/transports), GET 405 can decline an optional SSE stream and DELETE 405 can decline explicit session termination. Auto-era fallback follows the existing registry-owned legacy initialization path and records the returned version, consistent with [dated initialization version negotiation](https://modelcontextprotocol.io/specification/2025-11-25/basic/lifecycle). The requested profile remains separately recorded; a configured modern version alone does not establish modern discovery success.

Standalone modern health requires completed result semantics, a valid embedded discovery response and advertisement of the selected version. A failed health check leaves the established protocol version unset. This does not turn discovery health into full conformance, identity assurance or proof of application correctness.

Assurance-result `3.4.0` adds optional `measurements.scenarios[].controlledIdentity`. The experimental matrix is bounded to 64 declared cases and 64 observation/quarantine records. Its admitted contract records one tool, policy revision, scope predicates, declared identity roles, expected decisions and run-local alias references. Observations contain derived effective-actor/authentication/scope/delegation/approval match predicates, not actual principal strings or raw claims. An independent collector must resolve those predicates against the operator-approved contract; labels or signatures alone do not establish authentication or observer independence. Operators must supply non-sensitive run-local aliases, not credentials or personal identifiers.

Each non-control case references an earlier successful positive control on the admitted run, target, route, boundary and scope predicate. Both evidence freshness and operation-to-observation delay are bounded. Unknown roles or predicates remain incomplete. Known decision, actor, authentication or scope violations survive unrelated control gaps. Malformed/ambiguous rows are quarantined with safe declared case references and counts; valid independent failures survive, while matrix integrity remains blocked. Replay uses `admittedContract`, `recordedObservations`, `recordedGaps` and the recorded assessment clock. Case coverage IDs use digests to survive downstream case/punctuation normalization; readable case IDs remain in the assessment.

The identity envelope is `mcpval.controlled-identity-evidence`; current envelope/contract revision `1.1.0` adds signed `securityChallenge` declarations for the approved baseline. Revision `1.0.0` remains verifiable when those declarations are absent and does not establish challenge coverage. It uses the existing P-256/SHA-256/P1363 primitive and the shared bounded Core signed-evidence reader. Its typed `ComputePayloadDigest` defines signing input; state-envelope wire fields are unchanged. The importer requires the exact independently supplied contract, trusted observer key and explicit `ControlledIdentityAdmission`. Active scenario execution rechecks the run and configured target; route admission remains a host assertion, not an active route probe. The pack emits per-case coverage and a separate integrity gap in `controlledApplication`, without core-conformance credit. Cancellation before its atomic reconciliation leaves a matrix-level pending obligation, not fabricated completed cases. The component performs no target I/O; the library composes it only after explicit baseline admission. This does not complete production-observer or relay qualification.

Current comprehensive policy `2026-11-24.2` retains `assurance.requiredIdentityControls` and all three deterministic baseline claims introduced in `2026-11-23.1`. The optional selection stores the admitted contract/run/target/route, original bounded signed JSON, observer public key and distinct case references. Replay re-verifies the signature at the recorded assessment clock; mutable digest/key markers alone are insufficient. Actor substitution, insufficient scope and unauthorized actor/object challenges must satisfy their signed positive-control relationships and expected denials. Failed denials remain violations even if actor/scope match predicates are true. Quarantined envelopes and invalid/private-key inputs cannot be retained as baseline selections. Generic inventory and legacy matrix evidence remain readable without being promoted to verified baseline controls.

Controlled-state evidence contains run/operation/request/attempt/boundary bindings, approved actor/object aliases, identifiers bounded to 512 characters, lowercase 64-character digests, nullable observation clocks and predicate results, not raw application state or raw tool arguments. Contract windows use the serialized .NET `TimeSpan` string form. The nested evidence is the single source for recorded predicates, clocks, observer health/completeness, read counts and audit observations. A required write needs an observed matching change; an allowed no-op needs an already-satisfied predicate. A forbidden observed change fails immediately, whereas unchanged-state or absent-write conclusions require a complete consistency window. This does not establish the absence of unobserved transient changes. `retryPermitted` is always false.

The experimental `ControlledStateEvidenceImporter` accepts `mcpval.controlled-state-evidence` revision `1.0.0` with an operator-supplied admitted contract and trusted independent-observer public key. It bounds JSON to the existing one-MiB response limit and depth 32, rejects duplicate/unknown fields, verifies the canonical payload with P-256/SHA-256/P1363, checks issuance/expiry and observation chronology, and rejects contract substitution. The file cannot supply its own trusted key. Accepted assessments retain the envelope digest and verified key identity. A signature authenticates the admitted observer's assertion; it does not prove observer independence, truthful predicates or target correctness. Those remain operator/collector trust prerequisites. Direct in-memory reconciliation has no cryptographic provenance claim.

The scenario pack is evidence-only, performs no target I/O, and is not registered by default or exposed as a new CLI option. Instance identities preserve distinct operations, and interrupted pending coverage keeps its explicit controlled-application lane. Baseline coverage, core conformance and certificate eligibility do not gain credit from this optional lane. Fixed owned STDIO fixtures exercise actual write/drop/no-op/reject/partial-effect states, independent file reads, signed import and cleanup with an explicitly synthetic consistency-window clock. They do not qualify production observers, live eventual-consistency timing, identity enforcement, relay boundaries, or native platforms. The rule catalog revision is `2026-11-11.1`.

Hosts can reserve a `ValidationRunRequest` before preparing admitted evidence, compose a verified pack into that run's existing scenario registry, and execute the same captured request. The captured target digest is available before scenario execution, not only after CLI artifact orchestration. CLI plans and requests share the existing identity policy: HTTP endpoints use their redacted identity; STDIO commands use an opaque digest of the original command. Later configuration mutation cannot change the captured request. A mismatched run or target stays blocked, and cancellation before execution retains a controlled-lane gap without fabricating a completed assessment. These are configuration identity bindings, not independent proof of a backend, actor or route.

HTML and Markdown retain complete canonical claim detail and evidence references. XML retains run integrity, claim source/applicability and coverage observed outcomes. JUnit separates run integrity, host policy and claim outcomes; certificate nonissuance outside the provider profile is not a failed certificate requirement. SARIF invocation completion is independent of policy exit, following [SARIF 2.1.0, OASIS Standard 27 March 2020, sections 3.20.14 and 3.27.9-10](https://docs.oasis-open.org/sarif/sarif/v2.1.0/os/sarif-v2.1.0-os.html): non-failure result kinds use severity `none`. When lifecycle evidence is absent, no invocation outcome is invented; run properties retain uncertainty and the recommended exit. A recommended exit is not represented as an observed process exit.

HTML claim filtering is progressive enhancement over the complete static document. A fixed local script and stylesheet are allowlisted by exact CSP hashes; target text never becomes script or HTML. Search and outcome selection change claim visibility only, leaving the decision and canonical evidence unchanged. Controls remain hidden when scripting is unavailable. Fragment links reveal the selected claim without building selectors from target text. Print styling restores all claims even while screen filters are active and states the full print scope. Native off-screen layout containment does not remove claim nodes and is disabled for print; it is not evidence truncation or a virtualized-only evidence store.

Loading a `2.x` assurance artifact normalizes zero-denominator operational values to null, preserves genuine measured zero, records the original version in `run.sourceDocumentSchemaVersion`, and uses the current in-memory document version. Legacy target-resource values and limit flags lack resource-measurement provenance and become unavailable in the migrated view; transport request counters remain. Baseline comparisons preserve the source version. Original input bytes are not rewritten; an old signature still binds those original bytes, not a reserialized migrated document. Missing sample-window or resource provenance is not invented.

Catalog enumeration is bounded to 50 pages, 4,096 processed entries, 16 Mi retained payload characters and 4,096 cursor characters per catalog. Resource processing also respects its configured lower item limit. Authentication-required, cancellation, malformed page, transport failure, repeated cursor and budget termination remain separate from normal traversal completion. Rejected entries prevent a complete-catalog claim even when the last page was reached.

Schema guidance inspection uses JSON Schema draft 2020-12 (published 2022-06-16), including local JSON Pointer references, reference siblings, type alternatives, and separate `allOf`/`anyOf`/`oneOf` branches. It does not replace full schema validation or flatten a schema into a purported equivalent schema. Work is bounded to 4,096 indexing/inspection steps, depth 64 and 32 alternatives. Unknown dialects, external/dynamic references, nested resource scopes and unsupported conditional/pattern-dependent interpretation remain explicitly incomplete. Partial findings can be retained, but an incompletely inspected catalog has no aggregate readiness score.

Synthetic candidate generation is narrower than normative schema validation. It uses at most 64 generated values, depth 16, 64 Ki schema/candidate characters and 4,096 characters per copied literal. It declines unresolved, alternative-dependent or regex-dependent generation and requires the candidate to pass the existing validator against the original schema before dispatch. Missing schema, unsupported generation, exhaustion or a rejected candidate is inconclusive, not proof of target noncompliance. A schema-valid synthetic argument set is not proof of harmless application effects; execution policy still governs admission.

Client-profile summaries, model-evaluation companions, and audit manifests also use `2.x` contracts. V1 companions are incompatible by design.

Assurance-result `3.5.0`, client-profile summary `2.1.0`, model-evaluation companion `2.1.0`, and audit manifest `2.3.0` admit the `comprehensive` profile. Existing supported minor versions remain readable. Comprehensive policy `2026-11-23.1` is distinct from the existing inventory, CI and provider revisions. Its canonical `assurance.requiredExtensionIds` records operator-required extension scope: an empty array means no extensions were required; null or omission does not establish that scope and cannot earn comprehensive acceptance. Selected extensions need actual coverage; empty records, unknown outcomes and coverage-recorded failures cannot become ready. Unselected extension findings and unscored official failures remain visible without automatically becoming required obligations. General per-check completeness qualification remains tracked in the [recovery status](EnterpriseRecoveryProgress.md).

Optional `measurements.performanceTesting.loadTesting.timingSampleCount`, `peakInFlightRequests`, and `observationDurationMs` distinguish retained timing samples, observed overlapping collector requests and monotonic measurement duration. Missing historical fields are not measured zeroes. New collectors exclude absent, negative or non-finite timing values; an observed zero remains valid. A configured concurrency limit does not establish observed overlap. These records describe the collector's load interval, not target memory, independent server-side execution or an application workload SLA.

Execution plans retain the selected assurance profile even before execution. Result-less audits use that plan profile and leave termination, recommended assessment exit, and executed checks unavailable or empty; a successful dry run is not a completed assessment. Audit rule digests bind the selected assurance revision. Model-companion schema support does not enable model inference.

Audit manifest `2.1.0` adds optional `configurationSources`. Each entry identifies a canonical setting path, source (`default`, `file`, `profile`, `commandLine`, or `governance`), non-secret pointer, replaced source and override reason. It contains no setting values, raw file paths or arbitrary dictionary-key text. Existing `2.0.0` manifests remain readable and are not assumed to contain this evidence. Execution plans carry the same projection; offline-report session receipts include only their reporting settings. This operational metadata does not change canonical findings or scoring.

Audit manifest `2.2.0` adds nullable `runTerminationOutcome` and `recommendedExitCode` from the canonical result and shared exit-policy mapper. Plan-only audits leave both null; historical manifests without these fields do not establish execution completion. Full evidence remains in the digest-bound subject artifacts rather than a second manifest-owned claim store.

Configuration input has a separate `schemaVersion` contract, currently `1.0.0`. Omitting it preserves legacy interpretation; adding it does not alter normalized settings. Unsupported explicit versions fail preflight rather than being interpreted as current. The [published schema](Schemas/mcpval-configuration-v1.schema.json) is generated from CLI serializer metadata with `mcpval config-schema`; the [configuration guidance](../Mcp.Benchmark.CLI/README.md#configuration-files) describes migration and parser-only limits. This input version is independent of artifact and MCP protocol versions.

The `mcpval.official-conformance-evidence` wrapper has its own `1.x` contract. Import verifies the document contract, bounded structure, exact scenario check digests, pinned runner/package/requirement-set provenance, and target/protocol binding. Audit manifests bind the imported wrapper SHA-256 under `externalEvidenceSha256`.

Official runners may repeat a check ID for distinct parameterized assertions. New imported check assessments retain optional `sourceIndex`, the zero-based position in the original scenario checks array. Indexed evidence and claim references preserve every occurrence and its outcome without changing the official ID or raw checks digest. Reconciliation uses the same references. Historical assessments without an index retain their previous check-ID references; they do not prove that repeated occurrences were preserved.
