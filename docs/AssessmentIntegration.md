# Preparing an achievable MCP assessment

Start with the claim you need, not the number of report sections you want filled.
Execution permission, configuration, available fixtures, observer trust and report
detail are independent. An incomplete assessment is not automatically a server
defect, and a successful selected operation is not comprehensive assurance.

## Choose the evidence path

| Goal | Existing path | What still needs independent evidence |
| --- | --- | --- |
| Inspect a target | Explicit Safe inventory | Active behavior, authorization and business outcomes |
| Gate selected native checks without an official certificate | `native` contract 1.0.0, available since 3.3.0, with explicit Standard/Elevated admission | Full official conformance, independent security/identity evidence and application postconditions |
| Exercise approved arguments | Standard-mode explicit tool/prompt scenarios | Business postconditions and cleanup |
| Evaluate pinned official behavior | [Collection or import](OfficialConformanceAndExtensions.md#supported-execution-and-import-paths) | Fixture availability, admitted request paths and complete required coverage |
| Verify actor/scope/object enforcement | Signed controlled identity evidence | Independently observed effective identity and authorization decisions |
| Verify state changes | Controlled-state library import | Before/after observations from a trusted observer |
| Measure catalog responsiveness | Native count/duration catalog measurement | Application workload performance and target resources |
| Preserve reports for review | CLI output or opt-in wrapper artifact store | Access governance for shared readers |

Inspect `mcpval --version`, `mcpval config-schema --commands` and
`mcpval config-schema` before preparing automation. Pin the CLI and wrapper
packages together; command support and artifact schema versions are not inferred
from a matching major version.

`validate --dry-run` performs planning, not target assessment. Collection plans
identify known structural blockers and unknown runtime/fixture/credential
prerequisites without starting Node or contacting the target. A false completion
feasibility means blocked; null means not established. Supplying all runtime
dependencies cannot make the shipped remote DNS scenario admissible.

Comprehensive dry-run plans also expose `preparationErrors`, including absent
official/identity evidence and category requirements. Plan validity means the
plan was constructed; these execution prerequisites are not silently waived by
a planning exit zero.

Do not silently replace a requested comprehensive assessment with inventory.
Explain the blocker and obtain approval for a separate useful diagnostic scope.

Native and comprehensive preflight rejects exact tool, prompt or resource
selections combined with enabled malformed-envelope protocol/error probes.
Exact tool arguments also conflict with the broad security input-variation
category. These requests cannot be checked against the approved exact operation
and argument scope. Rejection is a configuration diagnostic (CLI exit `64`),
before target contact, not a server defect. A dry-run plan lists the conflict in
`preparationErrors`; its exit `0` means a plan was produced, not that execution
is ready.

For a saved positive check, explicitly choose the narrow active-inventory recipe
below with broad probes disabled. For broad protocol or security evidence, use a
separately authorized assessment. Do not remove exact-input restrictions merely
to obtain a passing result, and do not interpret inventory success as native or
comprehensive satisfaction.

## Native selected-scope diagnostics

**Available since 3.3.0:** first check `config-schema --commands` for the `native`
assurance-profile capability. A matching CLI package major alone does not
establish support.

For an owned or explicitly authorized target:

```bash
mcpval validate --server https://owned.example/mcp \
  --assurance native --mode standard --output ./native-reports
```

The `mcpval.native-selected-scope` contract revision `1.0.0` requires native
protocol and tool/resource/prompt catalog obligations. Catalog inapplicability
requires recorded authoritative capability absence, not unknown inventory.
Configured native categories and the recorded baseline scenario inventory are
also assessed. Optional disabled checks are explicitly excluded; exclusions
receive no pass credit. Disabling a mandatory category, incomplete pagination,
unavailable observations, authentication requirements and missing planned scope
cannot produce satisfaction.

The native status is `satisfied`, `issuesFound` or `incomplete`. It is independent
of full core conformance, security/operations assurance, client interpretation
and certificate eligibility. Native satisfaction does not make those other
assessments verified. This profile never issues certificates. Host policy remains
an additional gate; known failures are retained and policy failure can still
produce exit `1`. Default-policy outcomes are `0` for satisfied native scope,
`1` for observed issues and `2` for missing evidence. Usage, runtime, availability
and cancellation exits retain their existing precedence.

The CLI supports reviewed HTTP/HTTPS and STDIO targets. The MCP wrapper requires
an exact-target operator-approved **HTTPS** context containing explicit
Standard/Elevated execution admission; it does not accept an agent-controlled
mode or broaden its context contract to local commands. Use the CLI for reviewed
native STDIO runs. An older CLI missing the native manifest capability is
rejected before an approved context is consumed.

Strict native policy does not require unselected official/certificate evidence
or count explicitly excluded configuration debt as a native failure. The separate
assessments and excluded observations remain visible, and real native failures
are not suppressed by selecting this profile.
Observed violations/errors in independent evidence remain enforceable by host
policy. Explicitly selected extensions retain their additional policy
requirements even though their evidence is not credited to native scope.

## Fixture preparation checklist

Before any active run, the fixture operator records:

- Exact endpoint, protocol, allowed methods and argument shapes.
- Which operations are read-only, destructive, billable or externally visible.
- Allowed identities, scopes and object aliases; never credential values.
- Request count, concurrency, duration, response size and retry limits.
- Independently provisioned records or resources needed by each positive case.
- Expected postconditions and which observer can establish them.
- Cleanup owner, cleanup procedure and how failed cleanup is reported.
- Reserved run identity and correlation identifiers shared with observers.

The operator approves the effects. A generated argument, catalog annotation or
validator recommendation does not grant execution authority.

`TestExecution.RetryAttempts` is the number of retries **after** the first
transient HTTP discovery attempt (0-10); zero disables automatic retries.
`RetryDelayMs` is the initial backoff (0-60000 ms), doubling up to eight times
the initial value and capped at 60000 ms. A server `Retry-After` takes precedence.
These settings do not replay initialization, content reads, tool execution or
STDIO requests. Every retry consumes the shared request budget and obeys the
same cancellation/deadline and outbound policy as its initial attempt.

Latency-only and throughput-only catalog measurement now execute even when
concurrency testing is disabled; they use one in-flight request. Disabling all
three measurement flags schedules no catalog load work. These catalog samples
do not establish application-workload throughput or business correctness.

## Positive calls versus workflow correctness

Native `CustomScenarios` supplies one positive input object per exact tool name.
It derives explicit-only selection; `explicitInputsOnly` is not a configuration
switch. Duplicate cases, expected errors and result patterns remain unsupported.
Do not combine nonempty `SpecificTools` with custom inputs.

For example, a response containing the wrong business value may still be valid
MCP and schema-valid output. Positive completion alone does not assert equality
to an expected business value. Keep this distinction in automation and reports.

### One saved operator result assertion

An explicit tool scenario can additionally declare one private `resultAssertion`:
Use a qualifying CLI build whose `config-schema` includes this declaration;
support is available since 3.3.0. The older 3.2.0 package does not implement it.

```json
{
  "toolName": "get_counter",
  "parameters": {},
  "resultAssertion": {
    "pointer": "/structuredContent/value",
    "expected": 42
  }
}
```

The pointer is relative to the **completed JSON-RPC `result` object**, not the
envelope, and uses the text form of [RFC 6901](https://www.rfc-editor.org/rfc/rfc6901.html)
(April 2013). It must start with `/`, contain at most 512 UTF-16 code units and
16 segments, and use only `~0`/`~1` escapes. Array indices use canonical decimal
notation without leading zeros. There are no wildcard or URI-fragment semantics.

The explicitly supplied expected value must be a JSON string, number, boolean or
null, with at most 4096 UTF-8 bytes of encoded JSON. Strings compare ordinally;
numbers compare by exact decimal value without rounding (`42` equals `42.0`,
but not `"42"`). Missing is distinct from null. An absent selected value, wrong
value or wrong type in a completed protocol-valid result fails the assertion.
Authentication, interruption, required client input and unavailable valid
completion remain incomplete assertions, with the recorded reason.

This is an operator-policy objective, not an MCP requirement or an independent
business-effect observer. Tool protocol execution success remains separate from
assertion success. The private pointer and expected scalar are removed from
persisted configurations; input/assessment-scope digests bind the private
declaration. Coverage, scenario and observation records retain the stable check,
tool identity, outcome and operation evidence references, not private values.

The assertion adds no calls, execution mode, credential, retry or rerun authority.
Its positive call requires existing admission, exact selected arguments and an
unambiguous declared read-only tool without a contradictory destructive hint.
Annotations do not prove safety: the operator must approve the actual operation.
An unsupported or ambiguous declaration leaves the assertion incomplete.

For a narrow read-only job, explicitly select active `inventory` and disable
broader protocol/negative probes that are not admitted by the exact input scope.
That scope still reports incomplete full protocol/security assurance.
With the default balanced policy, an opted-in assertion blocks policy if its
value is wrong, missing, or its execution is incomplete, including on the first
run without a baseline. Each produces policy exit `1`; the assertion claim
remains `violated` for a completed mismatch and `incomplete` for missing
completion. Timeout, cancellation and runtime failures retain their higher
precedence exits. No new exit code or protocol requirement is introduced.
Unasserted inventory behavior is unchanged.

Use balanced policy on every run and add `--baseline <saved-result>` to compare
with accepted evidence. Do not use `--regression-only` to require continuing
satisfaction: it intentionally evaluates changes rather than enforcing every
current check. An unchanged failure is still a failure under balanced policy.
Advisory mode and explicit policy suppressions are not baseline acceptance.
Before saving a baseline, automation should require the exact assertion claim
to be `satisfied`, the selected gate to succeed, and no waiver of that assertion.
Restoring the expected result resolves the same claim only when observed again.
Changing/removing the assertion changes scope and makes the old baseline
incomparable; it is not a resolution.

The owned fixture `Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assertion.cjs`
accepts `--state-file <absolute-json-path>`. Keep that command and the saved
private configuration unchanged while changing the owned state file:
`{"mode":"complete","value":42}`, then value `41`, then no value, then
`{"mode":"input-required"}`, and finally the original value. The installed-CLI
integration executes this sequence, checks canonical JSON and HTML, and verifies
that invalid configuration makes no target contact. It can retain the complete
example and receipts under `MCPVAL_ASSERTION_EVIDENCE_DIRECTORY`.

#### Runnable owned check

Use an installed 3.3.0 or later CLI that exposes `ResultAssertion` in `mcpval config-schema`.
The following POSIX-shell example runs only the repository-owned read-only fixture;
Node is needed for this fixture, not for native CLI validation in general.
Run from the repository root, and keep the private directory for repeated runs:

```bash
CHECK_DIR="$(mktemp -d)"
chmod 700 "$CHECK_DIR"
FIXTURE="$PWD/Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assertion.cjs"
printf '{"mode":"complete","value":42}\n' > "$CHECK_DIR/state.json"
cat > "$CHECK_DIR/check.json" <<'JSON'
{
  "assurance": { "profile": "inventory" },
  "execution": { "mode": "standard", "maxRequests": 500, "maxConcurrency": 1, "timeoutSeconds": 10 },
  "validation": { "categories": {
    "protocol": { "testMessageFormat": false, "testNotifications": false },
    "tools": { "testParameterValidation": false, "customScenarios": [{
      "toolName": "get_counter", "parameters": {},
      "resultAssertion": { "pointer": "/structuredContent/value", "expected": 42 }
    }] },
    "security": { "testInputValidation": false, "testMalformedMessages": false,
      "testInjectionAttacks": false, "testAuthenticationBypass": false },
    "performance": { "testConcurrentRequests": false, "testResponseTimes": false, "testThroughput": false },
    "errorHandling": { "testInvalidMethods": false, "testMalformedJson": false,
      "testConnectionInterruption": false, "testTimeoutHandling": false, "testGracefulDegradation": false }
  } }
}
JSON
chmod 600 "$CHECK_DIR/check.json"
mcpval validate --server "node \"$FIXTURE\" --state-file \"$CHECK_DIR/state.json\"" \
  --config "$CHECK_DIR/check.json" --protocol-era modern --mcpspec 2026-07-28 \
  --policy balanced --output "$CHECK_DIR/baseline"
```

Inspect the returned canonical result. Select the assertion claim through its
`metadata.layerId == "operator-result-assertions"` and exact `subject`; require
`outcome == "satisfied"` and retain its `claimId`. Set `BASELINE_RESULT` to the
returned `*-result.json` path, then change only the owned target state:

```bash
printf '{"mode":"complete","value":41}\n' > "$CHECK_DIR/state.json"
mcpval validate --server "node \"$FIXTURE\" --state-file \"$CHECK_DIR/state.json\"" \
  --config "$CHECK_DIR/check.json" --protocol-era modern --mcpspec 2026-07-28 \
  --policy balanced --baseline "$BASELINE_RESULT" --output "$CHECK_DIR/changed"
```

Expected: exit `1`, completed protocol-valid tool execution, violated operator
assertion, and the exact claim in `policyDecision.blockingClaimIds`.
Use `{"mode":"input-required"}` to obtain incomplete assertion evidence (policy
exit `1`, not a business-value violation). Restore value `42` and compare against
the failed result to observe exit `0` and the same resolved claim identity.
The redacted saved result is evidence, not an executable private configuration.

The CLI can run this STDIO example; the GitHub Action can pass an operator-owned
private configuration through its existing `config-file` input. The local MCP wrapper's
active native route requires an operator-provisioned **HTTPS** context, not this
local command. Put the saved check in that approved context's native configuration;
each rerun needs fresh approval. An artifact resource read never authorizes or
performs a rerun. See [wrapper contexts](../mcpval-mcp/README.md#single-use-operator-approved-contexts).

For multi-step work, use an explicitly approved external orchestrator:

1. Reserve a run ID; freeze the intended operations, input schemas and effects.
2. Provision independent fixtures for isolated positive MCPVal calls where possible.
3. If a later step needs an earlier output, validate the selected value against
   its declared schema and allowed scope before using it. Zero or multiple
   matching values are incomplete selection, not permission to guess.
4. Execute only approved operations through a governed client. Count setup,
   retries, failed and timed-out attempts separately.
5. Correlate each operation with independently observed postconditions.
6. Record cleanup success or failure before declaring workflow completion.

An external orchestrator must enforce its own equivalent policy and budgets;
it does not inherit MCPVal's in-process limits merely by using the same endpoint.
Do not splice unrelated runs or external assertions into a fabricated canonical
MCPVal result. Retain a separate execution ledger with run/target/route, operation,
input digest, attempt/request IDs, timestamps, observed outcomes and cleanup state.
Do not retain raw credentials or unnecessary private payloads.

The existing library
[`ControlledStateEvidenceImporter`](../Mcp.Benchmark.Infrastructure/Services/ControlledStateEvidenceImporter.cs)
can import evidence that meets its signed state contract and produce an existing
scenario pack. It is not a CLI importer for arbitrary workflow JSON and does not
define a general workflow language. If the existing predicates cannot express the
postcondition, keep it separately attributed and unassessed by native assurance.

## Producing independent identity evidence

### Responsibilities

| Role | Responsibility |
| --- | --- |
| Fixture operator | Reserve run and object aliases, provision controlled state and approve operation effects |
| Identity operator | Provision distinct principals and controlled insufficient-scope/object cases |
| Observer implementer | Measure actual effective actor, decision and scope/effects with request correlation |
| Trust administrator | Approve observer implementation and public-key distribution independently of a submitted result |
| Assessor | Verify exact run/target/route/case/signature/freshness bindings and retain non-success evidence |

Roles need not be separate processes in a demonstration, but their authority must
be explicit. An assessor cannot establish production trust by generating a key
and signing its own guessed observations.

### Minimum collector mapping

Use the existing
[`ControlledIdentityObservation`](../Mcp.Benchmark.Core/Models/ControlledIdentityModels.cs)
and [signed envelope](../Mcp.Benchmark.Core/Models/ControlledIdentityEvidenceDocument.cs),
not a second observation schema:

| Observation | Producer must establish |
| --- | --- |
| Binding | Run, target, route, operation, attempt/request, actor/object aliases and argument digest |
| Effective actor | Independent authenticated/effective identity, not a caller field or locally decoded token alone |
| Authorization | Actual allowed/denied decision for the declared policy case |
| Scope | The declared object/effect predicate and its observed scope |
| Completeness | Preconditions, operation interval, observation time and complete observation window |
| Unavailability | Inconclusive/unavailable observation without invented successful predicates |

For authenticated-principal substitution, hold object and argument digest fixed
while changing the authenticated principal. The successful positive control must
precede the denial. A 403 alone cannot establish all these facts.

Choose identity contract/evidence `1.1.0` for caller-assertion substitution or
explicit `1.2.0` for authenticated-principal substitution. Delegated/on-behalf-of
chains remain unsupported until independently observed delegation relationships
can be bound; a delegation identifier is not that evidence.

### Reproduce the owned reference before integrating a real observer

After installing the [contributor prerequisites](ContributorEnvironment.md):

```bash
dotnet test Mcp.Benchmark.Tests/Mcp.Benchmark.Tests.csproj \
  --filter 'FullyQualifiedName~ControlledIdentityHttpIntegrationTests'
```

These controls use issued fixture credentials and a separately credentialed
observer endpoint. They check correct policy, deliberately broken actor binding
and unavailable observation. They demonstrate the producer/consumer boundary,
not an independent enterprise deployment.

For retained example artifacts, follow the
[owned identity pilot](../Mcp.Benchmark.CLI/README.md#reproduce-owned-examples).
Never reuse its signed evidence against another endpoint or run.

Next, implement the mapping against your own approved audit/event source. Compare
correct policy, deliberately broken binding and unavailable observer controls
before trusting that integration. Preserve its implementation revision and exact
run/package/runtime receipt.

### Key lifecycle

Keep signing keys with the observer. Distribute approved public keys out of band.
Record the key ID and validity interval with each envelope. Rotation requires
explicitly approving the replacement key and deciding whether archived evidence
under the old key remains acceptable. On suspected compromise, remove that key
from current admission and reassess affected evidence.

MCPVal verifies the supplied trusted key and evidence-age contract; it does not
supply an online revocation service. Successful historical replay is not proof
that a key remains currently authorized.

## Application performance without misleading populations

The default catalog workload measures `tools/list`. Omitted/null duration selects bounded
count-based probing; an explicit duration requests that interval subject to all
other limits. A capped/interrupted interval is not a completed duration run.

### Candidate: one explicitly admitted read workload

This is **post-3.3.0 candidate** behavior, not a feature of published 3.3.0.
Check the installed `mcpval config-schema`: performance custom scenarios must
support `WarmupRequests`. A matching version string alone does not identify the
candidate.

One performance `customScenarios` entry can reference an exact tool name in
`tools.customScenarios`. Arguments and the required scalar result assertion are
supplied **once**, on that tool entry. Performance `parameters` must be empty.
Tool discovery/execution must be enabled; safe mode, saved-plan bindings,
synthetic client-input exchanges, missing assertions and ambiguous catalogs
cannot authorize this workload. Read-only metadata is required before either
the functional invocation or the workload; it is not independent proof of effects.

The model is **closed-loop**: each worker starts its next read only after the
previous read completes. It is not a fixed-arrival-rate capacity test. Warm-up is
serial and separately recorded; its samples never enter measured percentiles or
throughput. `requestCount` is the measured count, `concurrentUsers` is the client
worker limit, and `loadTestDurationSeconds` bounds discovery, warm-up and
measurement together. Existing request, concurrency and per-request/global
deadlines remain authoritative. No calibration round or tool retry is added.

The 3.3.1 candidate scopes the HTTP transport limit to the admitted workload,
capped by `execution.maxConcurrency`, then restores functional-probe calibration
even after failure or cancellation. `readWorkload.effectiveTransportConcurrency`
records this limit separately from requested workers. It is not an independent
measurement of server overlap. STDIO exchanges remain serialized, so their
effective transport limit is one. Historical absent limits remain unrecorded.

Use an owned environment for workloads, not public Learn/GitHub reference
services. The following complete configuration exercises the owned counter
fixture. Its three measured requests demonstrate the contract, not an SLA or a
statistically representative percentile:

```json
{
  "assurance": { "profile": "inventory" },
  "execution": { "mode": "standard", "maxRequests": 30, "maxConcurrency": 1, "timeoutSeconds": 10 },
  "testExecution": { "retryAttempts": 0, "globalTimeoutMinutes": 1 },
  "validation": {
    "categories": {
      "protocol": { "testJsonRpcCompliance": false, "testMessageFormat": false, "testNotifications": false },
      "tools": {
        "testToolDiscovery": true, "testToolExecution": true, "testParameterValidation": false,
        "customScenarios": [{
          "toolName": "get_counter", "parameters": {},
          "resultAssertion": { "pointer": "/structuredContent/value", "expected": 42 }
        }]
      },
      "prompts": { "testPromptExecution": false },
      "resources": { "testResourceReading": false, "testSubscriptions": false },
      "security": {
        "testInputValidation": false, "testMalformedMessages": false,
        "testInjectionAttacks": false, "testAuthenticationBypass": false
      },
      "performance": {
        "testConcurrentRequests": false, "testResponseTimes": false, "testThroughput": false,
        "loadTestDurationSeconds": 10, "responseTimeThresholdMs": 10000,
        "customScenarios": [{
          "name": "owned-counter-read", "target": "get_counter",
          "requestCount": 3, "warmupRequests": 1, "concurrentUsers": 1
        }]
      },
      "errorHandling": {
        "testInvalidMethods": false, "testMalformedJson": false, "testConnectionInterruption": false,
        "testTimeoutHandling": false, "testGracefulDegradation": false
      }
    }
  }
}
```

Save this as `read-workload.json`. From a repository checkout, with Node and a
qualified candidate CLI installed, run this Bash example (quote equivalent
absolute paths when using PowerShell):

```bash
work="$(mktemp -d)"
printf '{"mode":"complete","value":42,"delayMs":30}\n' > "$work/state.json"
mcpval validate \
  --server "node \"$PWD/Mcp.Benchmark.Tests/Fixtures/Servers/mcp-fixture-assertion.cjs\" --state-file \"$work/state.json\"" \
  --config read-workload.json --protocol-era modern --mcpspec 2026-07-28 \
  --output "$work/reports"
```

Expected: exit `0` for this narrow contract; one functional read, one warm-up
read, three measured reads. The report retains broader core/security gaps rather
than issuing a comprehensive certificate.

- Set `responseTimeThresholdMs` to `1` to demonstrate an inclusive
  `average <= threshold` policy breach. This changes the objective; it is not
  evidence of a target regression.
- Keep the original configuration and put `"failAfter": 2` in the fixture state
  to make measured calls fail after functional validation and warm-up.
- Use `"wrongAfter": 2` instead to return valid, successful MCP replies with the
  wrong scalar during measurement. They remain failed workload reads, not useful
  throughput or an MCP schema violation.
- Put `"holdAfter": 2` in the state and set the workload deadline to `1` second
  to retain an unconfirmed attempt and unstarted measurements.
- Restore the healthy state and original configuration to verify recovery.
  Do not change the scalar expectation to make a wrong result pass.

A failed **or incomplete explicitly selected workload** blocks its operator
policy, including under inventory (exit `1`); incomplete claims remain
`incomplete`, not target violations. Explicit user cancellation retains exit
`124`. Invalid configuration is refused before target contact (exit `64`).

Canonical `performanceTesting.readWorkload` identifies the model, selected
operation, requested counts, warm-up, deadline, threshold, termination and
unconfirmed/unstarted measurements. `loadTesting` contains only the measured
population. Successful reads must complete their response contract **and**
satisfy the existing private assertion. Latency samples include recorded
non-success replies; throughput counts successful reads over the measured
client interval, including client scheduling/validation overhead. Missing
timings are not zero-millisecond success. Worker concurrency is not a connection
count or independently observed wire concurrency. Target resource telemetry,
generator saturation and independent effect observation remain unmeasured.
P50/P95/P99 use the shared nearest-rank percentile calculation; assertion
mismatches are an explicit subset of failed reads, not additional attempts.

The closed-loop limitation follows the
[k6 workload-model guidance](https://grafana.com/docs/k6/latest/using-k6/scenarios/concepts/open-vs-closed/).

### Separate observer/workload supplements

For an external application-workload supplement, record:

- Operation and input class, data size, concurrency and pacing.
- Setup/warmup and measured intervals, without silently excluding failures.
- Attempted, completed, failed and timed-out requests, including retry attempts.
- Queue/transport/client overhead only where independently measurable.
- Sample count, quantile calculation, stop reason and cleanup.
- Target CPU/memory only with an admitted target observer.

Compare catalog and business-tool samples separately. Fast discovery does not
establish fast application execution. A slow first call does not prove cold-cache
behavior; a few percentiles do not establish an SLA. Timeout durations must not be
counted as successful latency samples.

No arbitrary workload-result CLI import is currently supplied. Keep the supplement
separately attributed rather than using it to replace native measurements or
alter assurance scores. The bounded read contract above is not a general-purpose
load engine, a mutation workload or an independent target observer.

## Interpret gaps and choose the next action

| Recorded situation | Next action |
| --- | --- |
| Disabled by configuration | Review the requested scope; enable only separately approved work |
| Blocked by policy or exact inputs | Preserve the boundary; request a separately admitted run if needed |
| Collector structurally unsupported | Select a qualified evidence path or explicitly scoped diagnostics |
| Fixture or observer unavailable | Assign its preparation/integration to the appropriate operator |
| Interrupted or budget exhausted | Review bounded run requirements; retain completed observations and missing obligations |
| Historical reason unavailable | Keep it unknown; do not infer a mode or fabricate a cause |
| Inapplicable with a supported basis | Retain that basis and source; do not award pass credit |

Configuration-disabled required work remains evidence debt. Only justified
inapplicability changes the applicable denominator. Full report detail exposes
recorded evidence; it cannot execute missing operations.

## Independent pilot and acceptance handoff

These are acceptance tasks, not claims that an independent pilot has passed.
Formal human accessibility/comprehension studies are deferred for the next
scoped release and do not block it. Automated keyboard, contrast, reflow,
artifact parity and screen/print checks remain required; no human or full-WCAG
acceptance claim follows from those checks.
Use pinned candidate CLI/wrapper artifacts, not an unversioned package download.
Record package digests, operating system/runtime, target/protocol, private-config
digest, commands, exits and returned artifact paths. Keep credentials and private
expectations out of the handoff.

| Pilot | Preparation and responsible party | Acceptance evidence |
| --- | --- | --- |
| First successful assessment | Maintainer unfamiliar with the implementation; approved public and authenticated test endpoints | Follow the Quick Start without source inspection; identify inventory versus native scope and resolve a missing prerequisite from the diagnostic |
| Saved-check regression | Maintainer owns the read-only fixture and private check | Establish a satisfied first baseline, detect wrong/missing values, distinguish incomplete execution, and demonstrate comparable recovery without changing the saved check |
| Approved agent use | Operator provisions a private HTTPS context and credential alias | Agent obtains the same canonical outcome through `structuredContent`; reads retained evidence without a target call; consumed/expired approval cannot authorize a rerun |
| Authorization observer | Target/identity operators supply approved principals, allowed/denied object cases, independent audit access and trusted keys | Correct, deliberately broken and unavailable-observer controls retain exact actor/object/run bindings; no deployment-wide inference from one case |
| Report comprehension and accessibility | Human reviewer with keyboard plus VoiceOver or NVDA | Identify job, disposition, reason, next action and evidence; distinguish wrong result from missing evidence; reach the claim and return without focus loss at desktop and narrow widths |
| Sustained operation | Maintainer supplies an isolated owned endpoint and declared budgets | Retain attempted/completed/failed counts under duration load, auth loss, network faults and cancellation; no false pass, orphan process or corrupt completed bundle |

For each task, record the first point of confusion, assistance required, actual
versus expected outcome, and any inaccessible control. Automated browser checks
do not replace those human observations. Publication and independent observer
qualification require separate approval.

### Source boundaries for the saved-check and report decision contract

- [MCP 2026-07-28 tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)
  governs the completed wire result; private scalar expectations are MCPVal
  operator policy, not an added MCP MUST or evidence of an external side effect.
- [MCP authorization](https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization)
  governs HTTP authorization; STDIO credentials and process admission are
  separate. The [extension lifecycle](https://modelcontextprotocol.io/extensions/overview)
  does not promote optional extension evidence into core conformance.
- [Agent evaluation guidance](https://www.anthropic.com/research/demystifying-evals-for-ai-agents)
  distinguishes a returned answer from an observed environment outcome.
  Accordingly, result assertions do not establish model behavior, host
  enforcement or independently verified application effects.
- [NIST AI RMF 1.0](https://www.nist.gov/itl/ai-risk-management-framework)
  supplies risk-measurement context, not a certification earned by a CLI run.
  Heuristic promotion still requires the existing labeled/held-out calibration
  policy; no new model grader or runtime is introduced here.
- [WCAG 2.2 Recommendation, 2024-12-12](https://www.w3.org/TR/2024/REC-WCAG22-20241212/)
  supplies the acceptance criteria for information relationships, contrast,
  reflow, keyboard access, focus and meaningful labels. Browser automation and
  screen/print inspection are recorded separately from human acceptance.
