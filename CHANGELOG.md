# Changelog

All notable changes to this project will be documented in this file.

The format is based on Keep a Changelog, and this project follows semantic versioning for published artifacts.

## Unreleased

## 3.3.1 - 2026-12-06

Release candidate. Publication requires successful qualification and protected
deployment approvals; this heading does not claim publication.

### Added

- Add bounded saved assessment cases with explicit dependencies, typed bindings,
  run-owned writes, ownership/cleanup verification and private recovery journals.
  Cancellation stops new dispatch; uncertain effects remain visible without
  automatic replay. Journals use restricted Unix permissions or Windows ACLs.
- Add one bounded, explicitly selected read-operation workload using existing
  tool inputs and required scalar assertions. Keep serial warm-up separate from
  measured closed-loop latency/throughput, retain failed, unconfirmed and
  unstarted work, and enforce the operator's inclusive latency limit.
  A versioned required scenario preserves missing evidence across interruption;
  catalog calibration cannot turn an incomplete selected workload into advice.
  Owned fixture controls cover success, threshold breach, RPC failure,
  success-shaped wrong results, deadline expiry and non-read-only refusal.

### Fixed

- Validate workload-deadline smoke against recorded attempts and incomplete
  evidence instead of assuming one measurement always starts within a second
  on every runner. Preserve the one-second deadline and verify pre-dispatch
  expiry with a deterministic clock.
- Separate multi-operation functional smoke budgets from single-operation
  assertions and whole-suite limits. Keep dedicated timeout and cancellation
  controls unchanged while allowing bounded macOS package qualification to
  finish all required checks.
- Wait for owned integration-test processes and their streams to close before
  removing assessment workspaces. Keep teardown errors separate from the
  original failure and use bounded retries for transient Windows file locks.
- Bound cancellation-fixture startup by its existing overall test deadline,
  rather than timing out a still-starting launcher after ten seconds. Keep the
  post-cancellation journal and cleanup deadlines unchanged.
- Allow validation shutdown to finish its existing bounded artifact persistence
  before the command host forces termination. A 35-second validation shutdown
  ceiling includes the unchanged 30-second artifact budget; target dispatch still
  stops immediately and response drain remains bounded. Cancellation smoke now
  requires exit 124 rather than accepting a forced signal exit without reports.
- Check named publication prerequisites instead of GitHub's transitive
  `needs.*.result` wildcard so intentionally skipped main-branch mutation cannot
  suppress a qualified version-bump release or authorized publication retry.
- Run PR mutation only after successful core, security, packaging and smoke
  qualification. Keep `Build & Test` as the final required aggregate check so
  an upstream failure or skipped mutation cannot bypass merge admission.
- Build the wrapper in clean standalone-smoke checkouts and explicitly provision
  the owned nested wrapper's home/.NET runtime environment. Production STDIO
  environment inheritance remains restricted.
- Surface launcher output and the missing boundary on cancellation-smoke failure
  rather than hiding startup failures behind generic polling timeouts.
- Reset the Windows cancellation fixture's inherited ignore-Ctrl+C attribute
  before launching the CLI, and exercise an explicitly ignored starting state
  in native qualification. Production signal handling and cancellation
  assertions remain unchanged.
- Emit GitHub Actions annotations on stderr so structured stdout remains one
  JSON result in CI. Annotations stay enabled; integration tests exercise the
  GitHub Actions environment on every platform.
- Admit exact operator arguments against bounded `pattern` constraints and
  explicitly declared Draft-07 schemas, preserving the declared dialect.
  Per-match and aggregate regex budgets fail closed without synthetic fallback.
  Patterned values use a documented printable-ASCII syntax subset rather than
  treating .NET/JavaScript Unicode regex semantics as interchangeable.
- Apply policy-capped transport concurrency only during selected read workloads,
  restore functional limits on completion/error/cancellation, and report the
  effective limit separately from requested workers. STDIO remains serialized.
- Preserve observed tool input/output schemas and annotations in JSON discovery
  across modern, legacy and negotiated fallback routes. Distinguish absent,
  invalid-shape and withheld metadata without exporting credential-bearing
  objects or redacted executable placeholders. Reject ambiguous/unbounded JSON.
- Inspect individual request-cookie credentials, including quoted and duplicate
  values, before retaining metadata or bindings. Ambiguous cookie syntax makes
  retention unavailable rather than relying on whole-header matching.
- Strengthen hosted-mutation regression coverage for saved-plan admission,
  workload failure attribution and calibration boundaries without changing the
  mutation threshold or excluding production code.
- Restructure saved-plan guards to avoid definite-assignment instrumentation
  failures, and qualify array/scalar bindings, ownership/budget boundaries and residual outcomes.
  Response windows inherit a host clock so deadline clipping and the 500 ms
  shutdown limit can be tested deterministically without timing-dependent passes.
- Preserve completed saved-workflow call observations independently of blocked
  later cases, and retain metadata/disposition records for nonselected catalog
  tools. Report actual call populations and timing availability separately from
  required-case satisfaction and outstanding cleanup.
- Explain saved-case output binding failures at the producing case without
  disclosing private values. Keep created objects requiring recovery ahead of
  equally severe dependent blockers, with readable case IDs and stable claim IDs.
- Run the verdict mutation gate only on PRs, retaining failure evidence.
  Main pushes and manual runs rely on protected PR qualification without
  repeating mutation.
- Correct the candidate saved-assessment guide's write admission and ownership
  requirements, with an executable six-case fixture recipe and a failed-assertion
  control that retains cleanup.
- Make the HTML skip link transfer keyboard focus to the assessment decision,
  including without JavaScript; subsequent tab navigation continues inside the
  decision rather than restarting at the document navigation.
- Correct native-assessment and saved-assertion guidance to identify support
  shipped in 3.3.0 rather than describing it as unreleased.
- Place the recorded security-assurance outcome and evidence population beside
  diagnostic scores in HTML and Markdown. A high detail score no longer styles
  incomplete security assurance as successful.
- Retain dated protocol lifecycle guidance as non-applicable notes rather than
  incomplete target conformance obligations. Real violations and missing evidence
  remain blocking; a lifecycle notice earns no pass credit.
- Reject native/comprehensive exact-operation selections that conflict with
  enabled malformed-envelope or broad tool-input probes before target contact.
  Dry-run plans retain actionable preparation diagnostics without changing
  execution permissions or treating a planning exit as assessment success.

## 3.3.0 - 2026-12-02

Release preparation. Publication follows successful merge qualification and
protected deployment approvals; this heading does not claim publication.

### Added

- One opt-in private result assertion per explicit read-only tool scenario:
  bounded JSON Pointer plus typed scalar equality on the completed result.
  Existing scenario coverage records satisfaction, failure or incomplete
  evidence separately from protocol conformance; comparable baseline reruns
  preserve missing-versus-resolved semantics without storing private values.
- Opt-in `native` selected-scope assessment contract 1.0.0 with explicit
  Standard/Elevated admission, recorded required/observed/missing/excluded scope,
  and independent full-conformance/security outcomes. This profile never issues
  certificates or substitutes for official conformance.

### Fixed

- Strip transport diagnostic reasons and arbitrary metadata from saved assertion
  probe contexts before evidence identity and persistence. Canonical cloning
  applies the same allowlist defensively while retaining correlation and typed
  outcomes; target-echoed private input cannot become assertion provenance.
- Explain completed tool application errors with a sanitized, tool-specific
  operator-policy finding and corrective action. Explicit observed policy
  rejections remain separate from MCP requirements and heuristic advice; a
  failed call does not authorize an automatic rerun or prove absence of effects.
- Distinguish follow-up guidance after a passing selected gate from current
  blocking actions in HTML and Markdown. Safe inventory evidence gaps do not
  themselves authorize or require broader active collection.
- Explain the Safe inventory scope in the opening assurance summary instead of
  an unexplained incomplete-status triple, without changing canonical outcomes,
  hiding observed failures or removing recorded blockers.
- Preserve unavailable first-page resource/prompt enumeration and known blocked
  authentication probes as incomplete rather than target failures or framework
  errors. Error/recovery probes require an observed boundary: authentication,
  transient failure and local budget denial cannot prove error-handling failure,
  and an unobserved injected interruption cannot earn recovery credit.
- Send both required MCP response media types on raw JSON-RPC and interruption
  probes instead of a wildcard-only Accept header. HTTP rejection of a
  notification remains incomplete evidence, not a forbidden notification reply;
  HTTP 202 with a nonempty body does not earn notification-compliance credit.
- Gate opted-in incomplete result assertions under balanced/strict policy even
  without a baseline, retaining typed incomplete evidence and the existing
  policy exit `1`. Ordinary unasserted inventory behavior is unchanged.
- Record exact blocking policy claim identities after suppressions and use them
  to prioritize shared report actions and opening reasons. Wrapper text exposes
  the same claims, corrections and evidence references without recalculating
  policy. Historical missing attribution remains unknown.
- Retain protocol-probe admission denial as incomplete evidence instead of a
  framework error when an exact operation/input selection forbids the probe.
- Count completed catalog operations rather than HTTP success during performance
  measurement; preserve bounded RPC-error evidence without retaining error text.
- Enforce the configured positive average-response-time threshold with inclusive
  equality and a scoped operator-policy finding. Keep target attainment and
  report wording consistent; descriptive scores do not override the decision.
- Preserve partial performance observations on local validator faults without
  inventing target failures or passing incomplete measurements.
- Reject unsupported target-memory observation requests consistently across
  assurance profiles instead of silently ignoring them outside comprehensive.
- Admit the already-documented `native` profile in the GitHub Action's argument
  validation; active execution still requires CLI policy admission.
- Preserve extension read availability, authentication, cancellation and admission
  debt without calling unread content a verified integrity failure.
- Honor latency-only and throughput-only catalog measurement selection across
  demand planning, dispatch and coverage; disabled concurrency stays sequential.
- Require comparable target/protocol/material-scope identities for regression
  baselines, and distinguish disappeared observations from demonstrated resolution.
- Preserve exact evidence/claim identities and stronger conflicting observations,
  complete reconciliation references, and case-sensitive suppression targets.
- Correlate bounded HTTP SSE probe results, retain local denial as missing
  evidence, and advertise both required subscription response media types.
- Validate positive tool/prompt/resource responses against the negotiated schema;
  JSON-RPC errors are not successful executions and advertised catalog
  contradictions cannot become unadvertised passes.
- Preserve first-page resource-template debt and count empty tool discovery
  consistently in summary totals.
- Apply configured HTTP discovery retries/backoff without replaying initialization
  or content/effectful operations; cancellation and shared budgets remain binding.
- Update the wrapper and pinned conformance companion's SDK-compatible
  `cross-spawn` dependency to resolve GHSA-ghv9-86vm-4v8m without enabling shell
  or batch-file target execution. Adapter 1.0.3 registers its new manifest/lock
  identity without relabeling historical evidence.
- Retain typed wrapper rejection causes for oversized, malformed, missing,
  ambiguous and unsupported canonical results while preserving nonzero CLI exits
  and temporary-artifact cleanup.
- Align wrapper text with recorded execution, policy, blocking claims, coverage
  denominators and non-issuing profile semantics without recomputing assessments.
- Preserve producer-declared normative requirements and observed outcomes rather
  than deriving MUST/SHOULD or violations from severity; missing attribution stays
  explicit and cannot establish normative conformance.
- Require same-source report quality before release reservation and verify the
  full decision, reason and scope limitation on the first PDF page.
- Reject unsupported non-default execution controls before target work and strip
  private legacy execution-environment values from persisted clones.
- Preserve native facts across console, wrapper, human/machine reports, audit
  and client summaries; do not rewrite legitimate `schema` identifiers in SARIF.
- Use the actual canonical `policyDecision` field in wrapper summaries, with
  installed-CLI integration coverage rather than fixture-only property guesses.

### Changed

- Publish approved version-bump merges on `main` after all qualification gates.
  Same-version merges, PRs and default manual runs remain qualification-only.
  Explicit `publish: true` manual runs support release retries; immutable-tag,
  protected-environment and byte-aware retry protections remain required.

## 3.2.0 - 2026-11-30

Release preparation only. Publication requires final qualification and protected release checks.

### Fixed

- Protocol nonexecution findings distinguish admitted Safe policy, disabled active-mode configuration and unavailable origin instead of inferring Safe mode from disabled flags. Legacy descriptive scores remain explicitly unmeasured and cannot establish active compliance.
- Conformance setup guidance consistently separates native-only validation, credential-free original execution, opt-in adapted collection and saved-evidence import, including the required remote-DNS limitation.
- Adapter 1.0.2 launches the verified npm JavaScript entrypoint with the admitted Node executable and an argument array, avoiding direct Windows `.cmd` execution. Existing 1.0.1 evidence remains independently trusted; unsupported runtime paths are not promoted.

### Added

- Offline conformance feasibility in execution plans and audit `2.6.0`, derived from the adapter's own host/intention restrictions. Known-impossible required collection stops before setup; explicit diagnostic collection remains partial and non-certifying.
- Wrapper command-manifest admission checks exact supported CLI options before target work or consuming a single-use context. Metadata separates command capabilities, artifact contracts, operator limits and platform restrictions.
- An operator integration guide explains fixture preparation, independently observed identity evidence and key lifecycle, workflow postconditions and separately attributed application-workload measurements without inventing a native workflow engine.

## 3.1.0 - 2026-11-28

Release preparation; publication remains conditional on protected checks and deployment approvals.

### Added

- Opt-in single-operator durable report storage reuses committed redacted CLI bundles and the Action's integrity verifier. Validation returns opaque references; explicit MCP resource reads enforce expiry, store binding and byte integrity without rerunning targets. Storage is disabled by default and all admitted clients share the configured instance/root boundary.
- `health-check` and `discover` accept opt-in `--output-format json` using the existing CLI result/error envelopes. The local MCP wrapper returns native health and JSON discovery objects in `structuredContent.result`, with explicit malformed-output errors and unchanged nonzero outcomes. CLI human presentation and explicit discovery YAML/table output remain unchanged; upgrade both packages together.
- Explicit `--collect-conformance` integrates a separately attributed pinned external adapter without changing ordinary validation or dry-run behavior. Adapted v2 evidence records run-bound provenance and partial/unstarted debt; CLI prelaunch integrity, target/deadline/request admission and atomic artifact retention remain independent of upstream conformance outcomes.
- Opt-in signed identity contract `1.2.0` supports authenticated-principal substitution without requiring caller-identity arguments. Paired positive/denial observations retain signature, actor/object/input, run/route and freshness checks; older signed revisions cannot use the new role/challenge. Owned HTTP correct/broken/unavailable controls qualify this bounded path, not delegated identity or an external identity provider.

### Fixed

- Schema-choice advice abstains for dynamic/discovery-supplied selectors and no longer treats `actionUrl`/`actionPath` as closed-choice fields. Format guidance distinguishes relative URI references from absolute URIs without narrowing accepted inputs based on names.
- Confirmation wording remains metadata guidance, not evidence of human participation. Declared audit/approval text no longer lowers enterprise/internal heuristic risk, and the control-interpretation revision is recorded with the evidence.
- Performance duration is no longer ignored: omitted/null uses bounded count-based catalog probing, while explicit 1-3600 second values request duration measurement. Interrupted or capped intervals retain non-success evidence; configuration and schema admission reject invalid durations.
- Exact tool, prompt, and resource selections now constrain execution without hiding catalog entries. Custom tool/prompt inputs are explicit-only: unrelated discovered operations no longer fall back to generated calls. Ambiguous catalog identities, changed explicit inputs, and unselected HTTP/STDIO dispatch are rejected with retained execution gaps.
- Complete catalog binding is required at dispatch across native invocation producers, including security probes. Local selection denials cannot become successful sanitization evidence, and absent resource methods retain explicitly requested resource obligations.
- Security attack probes retain local policy denials and unavailable responses as inconclusive, never successful defenses. Interrupted advanced-probe obligations remain visible. Rule catalog revision `2026-11-28.1` identifies the updated evidence interpretation.
- Apps and Skills extension reads/listing now honor resource category admission. Operation-selection denials do not become target protocol findings; partial Apps observations remain retained.
- The local MCP wrapper rejects invalid explicit CLI paths, bounds aggregate worker admission and queued requests, settles blocked STDIO output on closure/failure, and guides unconfigured assessments toward explicit Safe inventory.
- Operator-owned credential aliases bind transient tokens to exact HTTPS endpoints without placing token values in MCP tool arguments. Child environments are allowlisted; availability probes receive no target credentials or signing keys. The legacy raw-token argument remains compatible and retains its documented client-history exposure.
- The official companion rejects unsupported and duplicate arguments before download or execution instead of silently ignoring them. Current authentication and fixture-applicability limitations are explicit; its trusted upstream pin and evidence authority are unchanged.

### Compatibility

- An explicitly persisted `LoadTestDurationSeconds: 60` now requests an actual duration interval. Omit the field or set it to null to preserve count-based behavior.
- Configurations that depended on generated calls outside a nonempty custom-scenario list must explicitly declare the intended operations. Restricted selection does not grant comprehensive coverage or authorize active parameter tests. See the [execution selection contract](Mcp.Benchmark.CLI/README.md).

## 3.0.0 - 2026-11-25

Release preparation: the heading date records preparation, not publication. The GitHub release records the actual publication timestamp after required gates and deployment approvals complete.

### Upgrade Summary

> **Breaking changes:** Read the [3.0 upgrade checklist](docs/SchemaCompatibility.md#upgrading-to-30) before updating automation.

- Upgrade the stable CLI and local MCP wrapper together within the same major release family.
- Handle nullable unmeasured values and the assurance-result `3.8.0` schema independently of the package version.
- Use explicit Safe inventory for first contact; the comprehensive default requires admitted active execution and signed/pinned prerequisite evidence.
- Correct invalid configuration and follow returned per-run artifact paths. Public redacted inputs cannot replace the original private execution configuration.
- Performance scope remains measured client/validator behavior, not universal target safety, memory or capacity certification. See [performance evidence and limits](docs/BenchmarkBaseline.md).

### Added

- GitHub Action typed run/artifact outputs preserve the human-readable console default. Each invocation uses isolated artifacts; bounded local inspection checks subject digests and run/target/exit consistency without recomputing policy. Missing/corrupt output cannot turn collector exit zero into acceptance, and only the current invocation is uploaded.
- Explicit prompt scenarios reuse the bounded synthetic client-reply engine over modern HTTP/STDIO, with exact observed request maps, immutable private capture and no automatic model/consent/filesystem behavior.
- Optional signed two-boundary relay evidence validates operator-declared mappings, per-boundary protocol/capability identity, response/error translation, correlation, deadlines/attempt budgets, cleanup and existing controlled-state effects. The owned fixture includes wrong-route/target/correlation/response-ID, identity, replay, late/lost-response, caller cancellation and unavailable-observer controls. Baseline state is independently read; cancellation with an observed write is not rollback. No production relay or independent external observer is certified.
- Declared scale workloads cover 10/100/1,000 catalog schemas, 100/1,000/10,000 obligations, 1/2/4/8 owned STDIO runs and a bounded session-repetition soak. Measurements disclose their local workload and resource scope rather than asserting universal capacity.
- Explicit positive tool scenarios support finite operator-supplied modern client-input rounds over HTTP and STDIO, with exact request matching, request-local capabilities, opaque-state echo, schema validation and bounded private capture. No model inference, automatic consent or filesystem discovery is enabled.
- Existing tool `CustomScenarios` support one bounded positive argument object per exact tool name. Inputs are privately captured and schema-validated, missing/ambiguous/disabled requests retain debt, and response errors or incomplete client-input requests do not earn positive execution credit. Patterns, expected-error scenarios, custom performance scenarios and automatic client inputs remain unsupported.
- Comprehensive security baseline admission uses the existing signed identity matrix for actor binding, scope enforcement and actor/action/object authorization. `--identity-baseline` and independently reserved `--validation-id` inputs are checked before target setup; STDIO forwards them only from operator-owned environment configuration. Canonical selection supports signature-checked replay, while missing controls remain incomplete.
- Owned SDK-backed HTTP identity pilot exercises valid actor/scope credentials, caller-assertion and object-policy denials, a deliberately broken policy, observer unavailability and contradictory counter evidence. It verifies target/observer credential separation, bounded process output and timed cleanup; results qualify only the trusted owned fixture and evidence pipeline.
- Experimental import-only identity-policy matrices retain authorization, effective-actor, authentication, scope, role-binding and positive-control outcomes separately. Signed evidence pins an independently admitted matrix and run/target/route scope; malformed rows preserve explicit integrity gaps without hiding other known violations. Assurance-result `3.4.0` adds the optional canonical assessment. No identity collector, target execution or default activation is added.
- Assurance-result `3.3.0` adds optional, bounded request-failure counts by normalized HTTP method, status and failure kind. Historical missing attribution remains unavailable. Saved artifacts reject malformed attribution; canonical cloning preserves privacy and isolates valid entries. Transport counters are not protocol-failure verdicts.
- Experimental controlled-application state evidence contracts, evidence-only scenario reconciliation and bounded signed import with operator-selected observer trust. Write/no-op/failed-write, unavailable observation, audit, cleanup and replay distinctions are retained in a separate lane. No default activation or automatic target invocation is added. Assurance-result schema is `3.2.0`; rule catalog revision is `2026-11-11.1`.

### Changed

- **Breaking release:** CLI and npm wrapper versions advance together to `3.0.0`; published `2.0.1` artifacts and their tag remain unchanged. Emitted assurance-result `3.8.0` includes the documented breaking nullable-measurement shape and stricter evidence/configuration admission. Historical `2.x` results remain readable through the explicit migration path; package versions and artifact schema versions are separate contracts.
- The wrapper requires a stable CLI from its own major release family before launching validation, health or discovery. Older/future majors, prereleases and malformed version responses fail with a structured upgrade error; the expected major derives from the package metadata rather than a second version constant.
- Production reports support system/light/dark themes, default-open collapsible reading sections, leading disclosure controls, in-place action evidence and a glossary in both detail levels. Local previews reuse canonical records, release their DOM on close and do not duplicate printed claims. CI/provider headlines honor the selected gate; template enumeration, recorded request timings and client-comparison explanations retain their distinct evidence boundaries.
- Report acceptance adds reproducible signed CI/comprehensive controls, including optional diagnostic failures and missing prerequisites. A single generated corpus manifest drives CLI/browser checks. Obsolete private report helpers were removed using Roslyn without changing live decisions.
- Validation uses the configured invocation deadline instead of an undisclosed ten-minute CLI limit; target resolution and session startup consume that same host deadline. Authentication discovery stays in authentication evidence and no longer fabricates tool inventory or execution success.
- Report actions preserve recorded severity, component/claim attribution and all distinct recommendations. Typed domains replace prose-based priority classification; optional outside-selected-scope findings remain visible separately. Comprehensive completion and non-issuing certificate profiles are framed independently.

- Report disclosures distinguish bounded domain groups from flat supporting rows. Native keyboard behavior, leading decorative chevrons, explicit capability labels and print evidence preservation reduce visual repetition without changing canonical results.

- The production HTML opening is target-led, with a dominant split decision panel and up to two supporting cards for agent capability/execution and the next existing ranked action. Domain disclosures are clearly labeled and closed initially; all included evidence still prints. Screen and print checks require the target and next action on page one for the synthetic corpus.

- HTML reports use a fixed decision/scope, coverage, priority-action, domain-evidence and provenance reading path, with the complete claims appendix last. Offline execution status, source-linked claims and explicit missing states remain separate from policy/certificate decisions. The shared light theme supports native disclosures and numbered A4/Letter Chromium exports; report-only contributor checks exercise synthetic CLI artifacts, browser accessibility and print parity.

- Completed prompt payloads are validated against the dated concrete `GetPromptResult`, not only its response union. Invalid content cannot earn execution credit; specific diagnostics remain available, and missing/unevaluable schemas remain non-success without target blame. Scenario evidence cannot borrow another planned/category scope, and conflicting child ownership cannot retain pass credit. Comprehensive policy, rule catalog and observed-surface revision are `2026-11-24.2`.
- The existing global timeout is enforced once per engine run. Native catalog collectors share a configurable cumulative character-admission budget, and plans/audits distinguish partial request-demand estimates from enforced limits. Saved-result admission rejects contradictory or ambiguous catalog measurements; direct rendering identifies invalid measurements instead of hiding them as missing. No unknown expansion is represented as measured work.
- CLI help and `config-schema --commands` metadata share the execution command definitions without host construction. The manifest separates root-only from inherited options and omits secret defaults. Action governance inputs forward typed CLI controls, rejecting malformed list/option-shaped values before launch.
- Relay baseline identity follows semantic scenario/policy/contract revisions rather than fresh-run signatures and clocks. Signed evidence is rechecked at the active run clock, and caller contracts are bounded before evidence hashing.
- GitHub Action comprehensive assurance forwards the existing signed identity-baseline and reserved validation-ID inputs, while retaining Safe inventory as its default. CI rejects interactive authentication; local CLI interactive authentication requires explicit invocation authority rather than configuration alone.
- Assurance-result `3.8.0` retains independently captured resource/prompt catalog identities; unknown historical inventories do not become empty successful catalogs. Observed-surface coverage checks all catalog items and configured execution evidence. Rule catalog/observed-surface revision is `2026-11-24.1`.
- Assurance-result `3.7.0` and comprehensive policy/rule catalog `2026-11-23.2` identify synthetic-client-input support and selected-scope policy interpretation. Verified unscored external coverage retains its optional requirement level; unselected extension and unscored external failures remain visible without becoming comprehensive policy blockers. Required failures, unknown scope and missing prerequisites remain blocking or incomplete.
- Assurance-result `3.6.0`, comprehensive policy `2026-11-23.1` and rule catalog `2026-11-23.1` identify explicit positive-input admission and privacy. Public clones redact argument objects to null without mutating runtime capture; redacted configurations cannot be replayed as empty arguments.
- The default assurance profile is comprehensive (`2026-11-23.1`), with fail-closed execution and official-evidence admission shared by CLI and library. Explicit inventory preserves Safe discovery. STDIO standard execution requires operator-owned process configuration, never agent-supplied evidence paths. Assurance-result `3.5.0`, audit `2.3.0`, and client/model companions `2.1.0` admit the new profile; canonical required extension selections preserve live/offline gating scope. Target memory, buffer-overflow and resource-exhaustion qualification are explicit additional requirements, not default pass claims; selecting them fails closed until their observer or isolated harness is available. Comprehensive acceptance qualification remains in progress in the recovery tracker.
- Identity envelope/contract `1.1.0` signs explicit challenge semantics. Legacy `1.0.0` remains verifiable without being promoted to baseline challenge coverage. Shared bounded cryptographic verification now lives in Core so live admission and recorded-time replay use the same checks.
- HTML overview and performance metrics use semantic fact lists instead of decorative tiles. The overview no longer repeats its metric summary or displays generic explanatory cards; recorded values and supporting evidence text are retained.
- HTML reports add hash-allowlisted local claim search/outcome filtering with unchanged decisions, complete no-script evidence and full-claim printing. Native off-screen layout containment retains every claim in the document; local synthetic scale measurements are not universal performance or accessibility certification.
- Assurance-result `3.1.0` adds optional recorded run termination, separate from target assurance; audit manifest `2.2.0` retains termination and recommended exit. Historical missing lifecycle evidence remains unknown. Rule catalog revision is `2026-11-10.5`.
- **Breaking artifact shape:** assurance-result `3.0.0` uses nullable values for unmeasured operational and target-resource metrics, retaining an explicit `2.x` migration path with original-version provenance. The typed assurance model and document type are unchanged. Rule catalog revision is `2026-11-10.4`.
- Calibration policy `2026-11-10.1` separates tuning diagnostics from holdout eligibility, requires reviewed source/scenario diversity and partition isolation, bounds input, and treats abstentions and undefined rates explicitly. Synthetic policy tests do not qualify production heuristic accuracy.

### Fixed

- Modern automatic tool probes now share the explicit positive-response contract: unfinished `input_required` interactions remain incomplete instead of falsely passing or receiving a missing-content violation. Completed application errors and malformed completed results cannot earn execution credit; schema violations retain a sanitized structured finding.
- Active STDIO validation no longer spends the full request timeout waiting for a notification reply and then invalidates subsequent tool/prompt/resource exchanges. Valid notifications use the existing bounded initialization observation window; unexpected responses stay visible, and partial frames or interrupted requests still invalidate the session. Actual CLI regression coverage verifies subsequent target-observed operations.
- Release review closes three client evidence gaps: call/read contracts require completed per-item operations, snapshot first-page success cannot prove catalog absence, and rejected template entries cannot establish an interactive surface or hide structured template failures. Interpretation revision is `2026-11-26.1`; neutral assurance and findings are unchanged.
- Client compatibility now distinguishes undiscovered surfaces from confirmed absence, retains known contract failures even with zero recovered components, and does not credit partial catalogs as complete metadata. Recorded snapshot and resource-template counts establish presence only, not successful call/read contracts; an empty static resource list does not hide templates.
- Protected calibration targets now retain the same server configuration across protocol and security checks. Receiver-side controls verify admitted protocol credentials, isolated no-credential probes, invalid-token acceptance and missing-credential outcomes without changing production authentication or golden scores.
- Client interpretation preserves exact catalog tool identities instead of hiding names containing `auth` or `schema compliance`. Missing metadata and uncompleted contract checks no longer receive satisfied credit; summaries retain required verification gaps. Applied interpretation revisions are replaced idempotently, separately from dated client requirement documents.
- The illustrative SystemImpact corpus now supplies explicit analyzer inputs and checks actual production observations rather than trusting stale stored predictions. Four stale observations were corrected without changing expected labels, qualification thresholds or review-only status.
- HTML generation shares static disclosure markup, indexes observation references and appends the canonical claim ledger into the report buffer without changing output bytes. The scale benchmark now measures HTML separately from Markdown; a shared-fixture Release allocation guard detects the observed 10,000-claim regression without omitting evidence. Historical timing measurements are no longer described as CI elapsed-time ceilings.
- The internal HTML model no longer carries obsolete alternative hero/release decisions. Provenance facts and governance notes remain explicit, with unchanged rendered output and one current decision narrative.
- Performance facts no longer invent universal 300 ms latency and 1% error-rate targets. Recorded measurements remain unchanged and are described as workload observations, not unrecorded service guarantees.
- Standalone HTML projection now uses the shared artifact culture and restores the caller's locale, avoiding mismatched decimal/percentage facts under invariant or non-US environments without changing canonical report formatting.
- The production container now pins the globalization-capable chiseled runtime required by report formatting. Container qualification checks actual offline HTML generation in addition to the version, catching missing runtime dependencies before publication.
- Canonical summary counters now include resource and prompt leaf outcomes, including authentication-required, skipped and inconclusive results; these can no longer disappear behind a tools-only summary pass rate.
- Resource reads and prompt retrievals require completed content evidence, not just HTTP success or metadata validity. Authentication-required, unavailable, input-required, cancellation and framework errors retain distinct non-success outcomes; generated-argument HTTP 400 no longer earns prompt execution credit. All resource content entries are checked, and private exception details are not emitted.
- Observed tool coverage requires a complete recovered catalog, one matching result per discovered tool and success evidence for configured invocation. Missing or inconsistent leaf evidence cannot inherit an aggregate pass; metadata-only Safe scope and known failures retain their distinct meanings. Extension-container lanes remain separate when validating planned scenario evidence.
- Outbound budgets reserve at dispatch rather than charging rejected or pre-cancelled requests. STDIO includes implicit initialization notifications, and shared HTTP request telemetry excludes preflight denials while preserving actual transport/response-limit failures. Atomic counters cannot overflow or grow after exhaustion. Zero-window STDIO reads do not consume partial response data before recovery.
- Scenario results must account for the pre-execution descriptor's identity, scope, layer and evidence lane. Ambiguous plans and duplicated or unrelated coverage cannot complete a planned obligation; missing evidence remains explicit after failure. Controlled-identity pack `1.2.0` retains scenario-level matrix coverage alongside its individual case evidence without core-conformance credit.
- Regression-only policy retains assessment-degradation enforcement when all new claims are outside the selected scope. Synthetic sampling rejects `tools` and `toolChoice` instead of accepting requests for an unadvertised capability.
- Public result cloning no longer retains opaque continuation state. Modern state-only continuations preserve empty and whitespace strings without interpreting their contents.
- Extensible JSON Schema evaluation derives from the pinned built-in 2020-12 dialect, preserving conditional requirements. Structural parameter-header inspection no longer depends on conditional argument generation. Ordinary HTTP RPC responses require matching request identity before success or session-state adoption; exception logs and returned failure text exclude arbitrary payloads while safe response-limit attribution is retained.
- Mutation-guided regression tests exposed undefined numeric finding requirements bypassing normal classification and unverified external decisions receiving high confidence. Only defined requirement overrides are now accepted; unverified decision confidence remains unavailable while recorded rejection/review outcomes are preserved.
- Milestone rule catalog `2026-11-22.1` accompanies acceptance and evidence-integrity repairs: failed/incomplete tool coverage remains blocking, exact counts prevent rounded coverage from hiding debt, and unsupported explicit tool/performance custom scenarios fail preflight. Saved signed baselines are reverified before read/clone; malformed official-check indices, identity collisions and contradictory prerequisite applicability are rejected. Repeated indexed conflicts retain distinct evidence references; unambiguous legacy identities remain stable.
- Canonical summary counters include recorded skipped, authentication-required and inconclusive tool outcomes instead of reporting zero while per-tool evidence contains those states. Non-inventory diagnostic rows are excluded; assurance decisions are unchanged.
- Modern HTTP tool calls mirror `Mcp-Name` and bounded static `x-mcp-header` parameter values, with exact safe-integer conversion, sentinel encoding and runtime-owned header precedence. Invalid annotations cannot receive metadata-only success or be invoked; incomplete schema inspection remains inconclusive. Captured header diagnostics omit mirrored values. Legacy requests do not acquire modern headers.
- Protocol format probes use the version-appropriate control method, and malformed-JSON probes preserve required transport headers. Unstructured HTTP front-door rejection no longer earns error-handling pass credit. Supplying a bearer token does not by itself make an explicitly public target require authentication.
- Pinned optional-SSE information remains not-applicable without success credit. Official checks marked untestable retain raw statuses and missing-prerequisite debt rather than becoming exercised violations; required missing evidence still blocks comprehensive acceptance.
- Baseline verification rejects marker-only evidence, tampered signed envelopes, incomplete challenge selection and quarantined raw observation data. Actor/scope challenges must satisfy their expected denials, not merely matched predicates. The CLI no longer adopts its run ID from evidence, and omitted `--assurance` no longer overrides the configuration with a stale inventory default.
- Genuine official conformance results can contain repeated check IDs for parameterized assertions. Import retains source-array indices and shared occurrence-specific evidence/claim references so repeated successes cannot hide a failure; original official IDs, bytes and digests remain unchanged.
- Empty selected-extension assessments no longer receive readiness credit, and coverage-recorded extension failures remain failures even without accompanying findings. Unselected extension findings and unscored official failures remain visible without becoming required comprehensive obligations. Dry-run audits retain the selected profile without inventing execution or assessment credit.
- Imported conformance evidence receives no current-run credit until bootstrap establishes a matching protocol; failed/cancelled bootstrap and negotiated mismatches retain their run outcome without CLI reattachment. Selected but absent extension assessments create explicit debt. Informational load-probe scope advice remains visible without becoming a required operational objective. The observed-surface pack (`2026-11-22.2`) independently checks all five built-in error-handling obligations and catalog latency, observed concurrency and throughput evidence. Missing enabled security results remain unavailable, not not-applicable.
- Generic catalog-load testing no longer invokes the first advertised target tool. Missing/invalid timings are excluded rather than converted to zero; optional sample count, monotonic observation duration and observed peak in-flight requests preserve measurement scope. Incomplete required timing samples cannot earn category-level success or performance-target credit. These measurements do not establish an application workload SLA or server capacity limit.
- Auto-mode standalone health checks now fall back to legacy initialization when modern discovery is unavailable, matching validation behavior while preserving explicit Modern requirements. Normal CLI and STDIO health output shows escaped observed protocol evidence instead of only the selected execution plan.
- Mutation qualification now rejects Stryker whole-method instrumentation rollback and log-inspection errors instead of accepting a misleading aggregate score.
- Auto-era bootstrap now enters actual legacy initialization after unsuccessful modern discovery, preserving the observed negotiated version; explicit Modern mode still fails closed. Declared and streamed oversized responses receive consistent failure attribution without double-counting, and cancelled request tokens are distinguished from other exceptions.
- Standalone modern health requires a schema-valid completed discovery response advertising the selected protocol version. Error envelopes, missing or incomplete discovery and unsupported version advertisements no longer establish healthy modern protocol status.
- Run requests freeze the existing canonical target digest before validation, allowing explicitly composed signed state-evidence packs to verify admitted run/target bindings during orchestration. CLI plans and host-neutral execution share one identity calculation; ordinary validation adds no target operations.
- HTML claim counts no longer appear in a duplicate table labeled as scores; the complete outcome table retains all six outcomes and an explicit recorded total.
- HTML claim articles, count tables and outcome filters now share readable outcome labels while retaining canonical outcome values and unchanged assessment decisions.
- The composite Action exposes the invoked collector's `exit-code` and preserves its step status after successful output publication. Output-publication failure exits `70` with a sanitized diagnostic; preflight rejection does not fabricate collector output. Sixteen actual YAML-owned shell tests cover collector codes, no-launch rejection and missing/unwritable outputs. The upload-on-failure condition is unchanged.
- Offline result round trips retain runtime-error and cancellation attribution. Returned framework errors cannot earn run-completion credit; completed Safe inventory and incomplete assurance remain distinct.
- HTML uses a static document opening, contents anchors and complete canonical claims, with hash-bound local assets and no target-supplied active content. Markdown no longer silently truncates canonical claims; XML retains claim references and observed coverage outcomes. SARIF distinguishes invocation completion from policy exit, and JUnit retains separate run-integrity and policy cases. Report-design and accessibility qualification remains tracked separately.
- Operational reports distinguish unavailable data from measured zero and disclose retained percentile windows. Actual CPU/working-set observations are scoped to the validator process and include concurrent activity; transport successes/failures do not establish target resource limits or exhaustion.
- Assurance-result `2.3.0` persists individual extension obligation coverage. Resolved scenario plans survive interruption before or during execution, and planning failures retain explicit unavailable scope. Malformed scenario evidence cannot duplicate completed extension assessments or earn pass credit.
- Post-run policy and provider interpretation use recorded assessment time rather than replay time. Saved results require explicit zoned timestamps; missing or ambiguous clock evidence is not silently replaced with current time. Canonical cancelled results retain exit `124` after terminal artifact persistence.
- Explicit validation reports publish atomically as a per-run directory containing all reports, optional companions/attestation and the audit manifest. Rendering failure, cancellation before commit or a destination collision does not publish a partial bundle. The MCP wrapper supports the new layout and legacy flat results, bounds artifact capture and rejects missing/ambiguous successful captures. Rule catalog revision is `2026-11-10.3`.
- Assurance-result `2.2.0` adds typed optional-capability observations while retaining `2.0.0` and `2.1.0` readability. Declaration alone, missing/authentication-required evidence and local policy denial do not prove method support or target noncompliance. Outcome taxonomy `1.1.0` adds `policyBlocked`; rule catalog revision is `2026-11-10.2`.
- Modern positive transport probes use `server/discover`, not removed `ping`. Tool structured output follows its actual introduction in June 2025 and arbitrary-JSON shape in `2026-07-28`; later restrictions are not applied to earlier extension fields. Client-side roots and sampling methods are no longer sent as server capability probes. Optional method support now requires correlated, schema-valid evidence; completion requests require an observed bounded prompt reference.
- SDK cache identity preserves header precedence, credential field boundaries and one selected credential snapshot. Waiters cancel independently; factory disposal drains owned initialization and invalidated cleanup and surfaces cleanup failures. Ordinary STDIO RPCs retain selected protocol/process identity, reject mismatched replies, bound interleaved notifications and prevent uncertain-session reuse; recovery cannot treat parser failures as success.
- Queued raw RPCs retain selected protocol, authentication, session and routing identity. SDK and raw transports share runtime-header ownership. Configured Safe execution rejects active/raw probe purposes, unknown operations, malformed SDK envelopes and unrelated HTTP verbs before dispatch, while preserving SDK discovery and session-bearing cleanup.
- Assurance-result `2.1.0` adds optional typed catalog and schema-inspection evidence while retaining `2.0.0` readability. Shared bounded paging now covers tools, resources, prompts and resource templates, preserves observed metadata on later failure, and distinguishes rejected items/pages, auth, cancellation and limit termination without persisting opaque cursor values.
- Tool guidance inspection resolves bounded local references and composition branches without schema flattening. Unsupported or incomplete inspection no longer receives whole-catalog readiness credit. Synthetic tool calls require an observed schema and a bounded candidate validated against that original schema; missing/unsupported candidates are not dispatched.
- Malformed resource, prompt and template entries no longer discard valid neighbors. Prompt argument shape failures and late analysis failures preserve observed metadata. Missing required template names are specification findings, distinct from advisory blank-name guidance. This repair introduced rule catalog revision `2026-11-10.1`.
- Configuration inputs support explicit schema version `1.0.0`, a serializer-derived published schema and target-free `config-schema` export. Legacy UTF-8 BOM files remain readable; malformed UTF-8 is a sanitized usage failure. Audit manifest `2.1.0` adds optional value-free configuration origins while retaining `2.0.0` readability.
- Health/discovery no longer overwrite file-supplied timeout budgets with implicit CLI defaults. Explicit timeouts still win; omitted settings retain configured budgets or the existing command defaults. Non-positive explicit timeouts are rejected before target contact.
- CLI host transport selection now shares one normalized configuration snapshot with the selected command instead of parsing raw input again. Invalid encoding, undefined enum values (including collections), duplicate aliases and zero-length inputs fail preflight; BOM/casing aliases also apply to config-only STDIO host selection.
- Explicit missing configuration files now fail before validation. CLI commands share bounded strict JSON loading, reject unknown/duplicate fields and invalid nulls, and support configuration field casing aliases without changing environment-variable key case.
- Validator callbacks now retain their shared result accumulator on late failures, timeout and cancellation. Completed category evidence survives sibling cancellation in sequential and parallel orchestration.
- Tool catalog parsing recovers valid neighbors around malformed metadata, reports rejected entries instead of an empty successful list, and retains earlier-page inventory when pagination is cancelled.
- AI-readiness inspection handles union types and boolean property schemas, matches required names case-sensitively, and no longer requires `minItems` merely because an array property is required. Finding catalog revision is now `2026-11-09.1`.
- Calibration policy `2026-11-09.1` rejects one-class corpora and missing or duplicate sample IDs before default-blocking eligibility.
- Raw RPC, POST and transport-probe requests now apply the selected authentication custom headers without mutating HttpClient defaults or restoring default credentials in explicit no-auth probes. Malformed-header diagnostics do not echo header values; captured request headers use canonical credential redaction, including cookies, passwords and credential-named headers.
- Disabled or custom-only error-handling configurations no longer trigger an implicit raw error-code probe; unsupported custom scenarios remain visible without target contact.
- Selected error-code checks now dispatch only their admitted payloads through HTTP and STDIO; local dispatch rejection remains inconclusive rather than target noncompliance.
- Cancelled, unavailable and ambiguous HTTP tool outcomes no longer earn execution-pass credit. Partial category, scenario-pack and nested transport evidence survives interruption into canonical claims and reports, with consistent terminal summaries.
- Runtime protocol/session/method headers cannot be overridden by auth headers; ambient runtime identity headers are rejected before contact. Raw JSON authentication evidence reflects the constructed request, and failed request construction disposes owned content.
- Session comparisons use transient request snapshots; raw session IDs are excluded from canonical serialization. Controlled positive, negative and concurrent-session fixtures qualify propagation independently of redaction.
- Raw RPC automatic retries are restricted to explicit discovery methods; initialization, tool calls and unknown methods are not replayed after uncertain timeout/503 outcomes.
- Calibration eligibility compares unrounded rates, with deterministic culture/order-independent reasons and separately rounded display metrics.
- The MCP wrapper now forwards protocol-era selections at the actual server boundary and propagates SDK cancellation into bounded CLI process ownership. Graceful shutdown waits for owned process/artifact cleanup; configuration failures clean temporary files without echoing exception payloads.
- Local and CI validation now exercise the SDK-to-wrapper-to-actual-CLI path against an owned STDIO fixture with receiver-side Safe-method auditing and cancellation/shutdown PID checks.
- Added an internal, versioned Windows Job Object supervision channel with atomic suspended assignment, explicit inherited-handle limits, overlapped control/output pipes, ready/resume admission and zero-active-process cleanup receipts. The wrapper rejects incompatible CLIs and has no taskkill/signal fallback. Native Windows qualification is a required release dependency and remains unobserved locally on macOS.

These are foundation repairs, not completion of the enterprise recovery program. See [implementation status](docs/EnterpriseRecoveryProgress.md) for open requirements and qualification limits.

## 2.0.1 - 2026-11-06

### Added

- Added bounded import of pinned official MCP conformance evidence with runner, package, requirement-set, scenario, target, and wrapper digest verification; contradictory native evidence produces a separate `EvidenceConflict` review decision.
- Added extension-aware applicability and provenance, automatic passive discovery, repeatable `--extension`, and separate extension assessments that do not inflate core score or trust.
- Added the Stable MCP Apps server-security pack for tool/UI linkage, extension settings, UI resource MIME/content, HTML5, CSP origin, permission, and executable-content analysis without rendering server HTML.
- Added the Beta MCP Skills security Preview for bounded catalog/manifest analysis and explicitly authorized SKILL.md digest, size, YAML frontmatter, prompt-injection, secret-request, and code-execution risk analysis without executing instructions or scripts.
- Added Official Conformance and Extension Readiness projections across Markdown, HTML, XML, SARIF, JUnit, canonical JSON, and audit manifests.
- Added signed ECDSA P-256 provider authorization grants and signed prior-run harness manifests, target/protocol/execution-plan/current-run binding, repeated-run admission, and a controlled end-to-end provider certificate proof.
- Added an isolated official-conformance companion with exact runner, requirement-set, frozen-scenario, raw-result, and transitive npm dependency locks.
- Added deterministic 50-run parallel isolation, 25-render concurrency, 1,000-evaluation soak, structural HTML accessibility, WCAG AA token, and browser desktop/mobile/keyboard proofs.
- Added a repository PR/merge/release readiness skill that audits documentation and STDIO-wrapper drift, composes existing local gates, and verifies protected checks plus NuGet/npm publication.

### Changed

- **Breaking:** replaced the V1 global score, L1-L5 trust, baseline verdict, and generic overall gate with V2 typed claims, independent core/security/operations assessments, assurance profiles, explicit certificate eligibility, and stable incomplete-evidence exit semantics.
- **Breaking:** canonical validation artifacts now use document type `mcpval.assurance-result` and schema version `2.0.0`; V1 artifacts are not accepted as V2 baselines or offline report inputs.
- Added `--assurance inventory|ci|provider` consistently across the CLI, GitHub Action, and local MCP wrapper.
- Reports and automation now consume the canonical V2 assurance object; SARIF emits actionable non-success claims and JUnit groups claims by assurance dimension.
- Removed the dormant V1 trust calculator, verdict engine, duplicate decision manifest, policy branch, report fallbacks, and calibration corpus so V2 claims and independent assessments are the only decision pipeline.
- Provider assurance, baselines, policy, console output, reports, audit identities, and exit codes now consume the final V2 assurance state after external evidence and current-run receipts are attached.
- HTML reports now lead with tested scope and the assurance interpretation, use neutral surfaces with semantic status rails, keep run metadata secondary on mobile, and move terminology into a collapsed reference appendix.
- The local MCP STDIO wrapper now describes safe-mode evidence limits explicitly, declares trust metadata in tool output schemas, and selects standard mode only for operator-configured provider assurance.

### Security

- Updated the local MCP wrapper to patched MCP SDK and Zod releases and refreshed transitive dependencies so the production npm audit reports zero vulnerabilities.
- Replaced the expired long-lived NuGet API key with NuGet.org Trusted Publishing and a short-lived GitHub OIDC credential.

### Fixed

- Canonical results no longer persist SDK runtime tool handles, and offline reporting tolerates older `1.x` artifacts that contain them.
- Draft 2020-12 tool schemas now accept unknown extension keywords such as GitHub MCP's `x-mcp-header` as annotations while continuing to validate known constraints.
- Client-profile compatibility coverage now remains in its own lane and cannot alter the neutral core score, evidence summary, or deterministic verdict.
- Advisory policy now returns a successful exit for expected coverage-limited safe-mode results while execution errors, cancellation, and incomplete execution remain blocking.
- Modern stateless bootstrap evidence now records healthy disposition and discovery duration, and reports no longer describe `server/discover` as an initialize handshake.
- Remediation reports preserve finding-specific recommendations and classify missing active protocol evidence with protocol work instead of advertised-capability fixes.
- AI-readiness schema markers now match semantic tokens instead of substrings, avoiding false enum recommendations for prose such as `scoped` and `TypeScript`.
- Official conformance import now fails closed on missing, unexpected, empty, or misclassified frozen scenarios and verifies the exact bounded `checks.json` bytes before parsing.
- Normative security violations now contribute to deterministic security assurance instead of remaining outside the security reducer.
- HTML reports now use assurance terminology, provide console-clean offline icons, meet WCAG AA text contrast, and retain bounded mobile table scrolling.
- Safe-mode reports now distinguish catalog validation from tool invocation, resource reads, and prompt execution; omitted tool annotations retain their MCP-defined defaults, and coverage exclusions remain provider-policy evidence rather than specification failures.
- GitHub Copilot Cloud Agent compatibility now treats missing explicit destructive hints as an advisory because MCP defaults omitted write-tool hints to destructive and GitHub does not document explicit hints as an admission requirement.
- AI-readiness enum and format advisories now derive schema intent from parameter names and titles instead of incidental words in free-form descriptions.
- Offline HTML rendering now displays the canonical persisted MCP schema version instead of a renderer-default profile.
- The local MCP wrapper now preserves numeric V2 exits for CLI outcomes and maps wrapper launch failures and timeouts to stable runtime exits.
- Canonical assurance threshold reasons now use culture-invariant percentage formatting so report snapshots remain byte-stable across operating systems and CI runners.
- Local and GitHub build gates now share one benchmark-catalog contract using the V2 `AssuranceReduction` workload name.
- NuGet and npm publication now run as independent protected lanes so one registry outage cannot suppress verification of the other; the GitHub release still waits for both.

## 1.1.33 - 2026-08-23

### Security

- npm publishing now uses GitHub Actions trusted publishing directly to the final channel tag without a long-lived npm token.

### Fixed

- npm publication verifies the final `latest` or `preview` tag without unsupported post-publish OIDC tag mutations.

## 1.1.32 - 2026-08-22

### Security

- Pull-request package jobs now use read-only permissions; package attestations and all deployments are isolated to guarded main-push jobs.

### Fixed

- Immutable release tags are reserved only after every package, container, standalone, and cross-platform install smoke succeeds.

## 1.1.31 - 2026-08-21

### Fixed

- Legacy GHCR channel aliases without OCI version metadata are migrated only when their digest exactly matches an immutable release tag.

## 1.1.30 - 2026-08-20

### Fixed

- Registry publication now waits for NuGet/npm indexing before verification and audits signatures from an installed npm package.
- Successful npm promotion removes stale temporary candidate tags.

## 1.1.29 - 2026-08-20

### Fixed

- Packed npm smoke now launches the installed server directly with Node and awaits process exit before deleting temporary files.

## 1.1.28 - 2026-08-20

### Fixed

- Windows clean-install smoke now invokes the platform-specific npm command when installing packed artifacts.

## 1.1.27 - 2026-08-20

### Fixed

- Windows clean-install smoke now converts Git Bash paths before embedding a local NuGet feed in configuration.

## 1.1.26 - 2026-08-20

### Fixed

- Composite Action package smoke now installs from an explicit isolated local NuGet source configuration.
- Windows standalone archive smoke now extracts ZIP payloads with a ZIP-aware tool.

## 1.1.25 - 2026-08-19

### Added

- First-class MCP guideline rule pack metadata for tool, prompt, resource, and protocol guidance findings.
- Structured optional capability findings for `roots/list`, `logging/setLevel`, `sampling/createMessage`, and `completion/complete`, including declaration mismatches.
- JUnit report output for CI systems that ingest test-style artifacts.
- Snapshot approval tests for Markdown, HTML, XML, SARIF, JUnit, and JSON report outputs.
- Reusable compliant, partially compliant, and unsafe MCP fixture profiles for regression testing.
- Runnable compliant, partially compliant, and unsafe STDIO MCP fixture servers for process-backed regression and demo coverage.
- Hardened Docker distribution path with GHCR publishing, OCI SBOMs, and provenance metadata.
- Additional AI-readiness schema findings for required arrays, fixed-choice string parameters, and missing structured format hints.
- Destructive-tool confirmation guidance heuristics for tools that declare `destructiveHint` without describing confirmation or warning expectations.
- Prompt metadata guidance findings for missing prompt descriptions, missing argument descriptions, multi-input complexity guidance, and safety-sensitive prompts without warning language.
- Tool pagination findings for unstable cursors and large unpaginated `tools/list` catalogs.
- Resource guidance findings for missing MIME metadata, unclear URI schemes, and parameterized resource templates without ergonomic metadata.
- Embedded MCP `2026-07-28` schema support, modern `server/discover`, required per-request metadata and `Mcp-Method` HTTP headers, typed result envelopes, cache metadata, subscription acknowledgment, and modern/legacy protocol-era selection.
- Deterministic outcome, evidence-coverage, trust-limit, client-profile, operational-metric, and policy-result contracts across canonical JSON and companion formats.
- Explicit single-owner open-source governance, signed-evidence/recovery procedures, and fail-closed history/sensitive-artifact checks.

### Changed

- Capability negotiation now records optional capability support discovered during protocol validation.
- Contributor workflow now includes tracked repository validation scripts and fixture-profile guidance.
- Release distribution guidance now documents the GHCR image alongside NuGet, npm, and standalone binaries.
- HTML reports now surface Run Status, Deterministic Verdict, and Trust Level as separate top-page decision cards.
- Public documentation now describes the current explicit-output artifact set, including audit manifests and the HTML decision surface.
- Safe mode is discovery/static analysis only; reports now expose skipped and unevaluated dimensions instead of treating missing evidence as success.
- Deterministic baseline/protocol/coverage verdicts are authoritative. Weighted score and L1-L5 trust remain descriptive and are capped by blocking security evidence, MUST failures, incomplete evidence, and authoritative reject verdicts.
- L5 human-readable wording is now `High Assurance` and explicitly does not represent formal certification or accreditation.
- Canonical validation and client-profile artifacts use schema version `1.1.0`, include validator provenance and final policy/verdict/coverage fields, and preserve same-major ingestion compatibility for older producer metadata.
- SARIF invocation status and properties, JUnit policy/error test cases and durations, Markdown/HTML evidence language, and profile summaries now project the same final canonical gate semantics.
- Composite Action validation evidence uploads run even when strict/balanced policy returns a nonzero exit.
- NuGet/npm packages, package SBOMs, checksums, release SBOM, signatures, and standalone archives are durable GitHub Release assets; GHCR mutable aliases use OCI version metadata for monotonic promotion.
- Release checksum subjects use portable bare filenames so signature backfill can verify every generated asset.
- Build validation fetches complete Git history before applying the sensitive-artifact publication gate.

### Security

- Release outputs now include stronger supply-chain trust signals across standalone binaries, packages, and container images.
- STDIO commands remain fully redacted in plans/artifacts while execution uses the reviewed in-memory command; process environments, output, framing, and shutdown remain bounded.
- Canonical clones remove raw HTTP/STDIO payload previews, headers, response bodies, exceptions, and target output; session logs no longer print response bodies and redact cookies, MCP session IDs, OAuth fields, known GitHub token forms, JWTs, and private keys.
- Authenticated automation supports environment `SecretRef` credentials so tokens do not enter process arguments or persisted configuration.
- Container builds pin the immutable .NET SDK `8.0.419` and runtime `8.0.25` image manifests, preventing moving-base drift from bypassing the exact SDK contract.
- Test dependencies no longer include unused Testcontainers/SSH.NET packages, and WireMock resolves a patched Scriban release.

### Migration Notes

- Pin `--mcpspec` and `--protocol-era` when reproducibility across protocol revisions is required. `latest` resolves to `2026-07-28`; legacy-only servers should select a supported legacy profile explicitly.
- Consumers parsing canonical JSON, client-profile summaries, SARIF, or JUnit should accept additive `1.1` fields and use deterministic verdict/policy fields for admission decisions. Do not gate on compliance score or trust label alone.
- CI workflows using the composite Action should keep `upload-artifacts: 'true'` so reports are retained on policy failure. Treat a nonzero validation exit as a completed evidence-producing policy decision, not automatically as transport failure.
- L5 remains enum-compatible as `L5_CertifiedSecure` in the 1.x API, but its human label is `High Assurance`; integrations must not present it as independent certification.
