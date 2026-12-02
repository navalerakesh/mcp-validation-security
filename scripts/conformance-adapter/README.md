# Pinned HTTP conformance adapter

This is an **adapted external execution** of the official
`@modelcontextprotocol/conformance@0.2.0-alpha.12` runner, not a new conformance
engine or an untouched official execution. Source authority:
[`f44482ba17df816d3176962a11cdf36aec9bda00`](https://github.com/modelcontextprotocol/conformance/tree/f44482ba17df816d3176962a11cdf36aec9bda00).
The original requirement inventory and package integrity remain owned by
`Mcp.Benchmark.Core/Resources/official-conformance-pin.json`; dependencies remain
owned by `scripts/official-conformance-package{,-lock}.json`.

Adapter revision **1.0.3** updates the locked `cross-spawn` dependency to 7.1.2
for GHSA-ghv9-86vm-4v8m. Its manifest and dependency-lock digests are registered
as a new exact identity; the upstream runner, requirement set and adapter code
bytes are unchanged. Historical 1.0.1/1.0.2 evidence retains its original identity
and cannot be relabeled as 1.0.3 evidence.

The current revision retains the 1.0.1 fix that explicitly passes `pin.requirementSet.revision` as
the upstream runner's protocol-version argument for every scenario. Scenario
introduction dates are not execution-version selectors. Earlier adapter
revision 1.0.0 inferred the version and could run older scenarios as 2025-11-25 while
labeling the wrapper 2026-07-28; their artifacts are diagnostic-only and must not
be trusted as modern execution evidence.

## Fixed entrypoint and configuration

### Contributor wire tests

The wire suite requires the isolated locked runner installation, not the wrapper's
dependencies. Prepare it before opening any owned test listeners:

```sh
runtime="$(mktemp -d)"
cp scripts/official-conformance-package.json "$runtime/package.json"
cp scripts/official-conformance-package-lock.json "$runtime/package-lock.json"
npm --prefix "$runtime" ci --ignore-scripts
MCPVAL_ADAPTER_TEST_INSTALLATION_ROOT="$runtime" node --test scripts/conformance-adapter/adapter.test.mjs
```

Keep the temporary installation for diagnosis or remove that specific directory
after tests finish. Missing prerequisites fail before target listeners start.

Requires Node 22.19+ (including synchronous module hooks) or Node 24+.
Raw `node:http` qualification currently requires **exactly Node 24.19.0**.
Other runtimes retain the existing dispatcher paths and report the two raw
header scenarios as `raw-http-runtime-unqualified`.

```sh
node scripts/run-official-conformance.mjs --adapter-config ./adapter-config.json --output ./adapted-evidence.json
node scripts/run-official-conformance.mjs --adapter-config ./adapter-config.json --adapter-readiness --output ./readiness.json
```

These explicit commands download and integrity-verify the locked runner.
Importing the companion module, displaying help, and ordinary native validation
do not install or execute it. No arbitrary runner path or extra arguments are
accepted. The original `--url ... --output ...` command remains the unauthenticated
v1 companion. Adapted mode disallows `--results-dir`, `--url`, and legacy timeout
switches; the nonsecret configuration is the sole execution policy.

Configuration shape (the illustrative `scenarioAuth` array must be expanded to
**every** scenario in the existing pin, including not-scored scenarios):

```json
{
  "validationId": "caller-reserved-validation-id",
  "target": "https://owned.example/mcp",
  "credential": {
    "target": "https://owned.example/mcp",
    "environmentVariable": "OWNED_MCP_TOKEN"
  },
  "scenarioAuth": [
    { "scenarioId": "tools-list", "intention": "credential" }
  ],
  "allowHttp": false,
  "allowPrivateAddresses": false,
  "limits": {
    "maxRequests": 2048,
    "maxConcurrency": 8,
    "maxResponseBytes": 16777216,
    "maxOutputBytes": 262144,
    "maxEvidenceBytes": 8388608,
    "scenarioTimeoutMs": 30000,
    "runTimeoutMs": 600000
  }
}
```

Only the environment-variable **name**, never its value, goes in configuration
or argv. Hosts supply a transient bearer token through that variable in a
minimal child environment. Tokens must be 8–4096 characters in bearer-token
syntax. OAuth acquisition/refresh, cookies, command credentials and arbitrary
headers are unsupported. No credential value is needed for readiness.
`validationId` is optional configuration: 1–128 ASCII letters/digits or `._:-`,
starting with a letter/digit. If absent, each invocation creates a fresh UUID.
Both adapted evidence and readiness descriptors require the resulting ID.
The built-in host must compare it to its own reserved run ID when supplied;
matching adapter hashes alone do not establish fresh collection.

Optional `caCertificate: { "target": "<exact target>", "filePath": "<absolute PEM path>" }`
adds an operator-owned CA to this run's client trust only. No global CA store or
certificate-verification setting is changed. The file must be a regular,
non-symlink file owned by the current Unix UID, without group/world write access.
Bounds come from `manifest.json.tls`: 64 KiB and eight CA certificates.
Noncertificate content, private keys and non-CA certificates are rejected.
The reference is accepted only for an HTTPS target; it cannot imply TLS on HTTP.
Platforms without an inspectable Unix owner fail closed for this option.
The parent captures the CA once; every worker uses that same in-memory public PEM.
Native chain verification and `tls.checkServerIdentity` for the **physical target**
remain mandatory, including deliberate DNS-test Host overrides.

Intentions are explicit: `credential` adds the referenced bearer token only
when the scenario did not supply Authorization; `preserve` supplies nothing;
`omit` supplies nothing and rejects a contradictory explicit Authorization.
Explicit empty or wrong Authorization is never replaced with the valid token.
All URLs must be canonical, exact matches, without userinfo/query/fragment.

## Execution and request-path audit

The package ships only a minified CLI, without public programmatic exports.
The worker's hash-checked module loader removes the terminal CLI bootstrap
at the marker recorded in `manifest.json` and exposes the existing
`runServerConformanceTest`/scenario lookup bindings. It never changes scenario,
connection, assertion, prerequisite-marker, requirement-set, or wire-validator
code. It also substitutes this bundle's `http`/`node:http` import with
`runner-http.mjs`, as declared in the manifest. Other modules' HTTP imports and
global `http.request`, `https.request`, and fetch functions remain unchanged.
A changed bundle fails closed. No transformed bundle is written to disk.
The upstream runner receives **no outputDir**, so it cannot write raw check files.

One worker executes at a time, with no inherited environment and a bounded heap.
Its supported Undici global dispatcher governs native fetch, SDK
StreamableHTTPClientTransport fetch, and Undici requests within that worker;
`globalThis.fetch` is never replaced. The locked SDK's
`client/streamableHttp.js` and `shared/transport.js` use these fetch paths.
The source audit covers `connection/{sdk-client,stateful,stateless}.ts`,
`scenarios/server/{stateless,sse-multiple-streams}.ts`, and the remaining pinned
scenarios' connection helpers.

The three formerly blocked request paths are conditionally qualified:

- `http-header-validation` and `http-custom-header-server-validation`: the
  bundle-scoped HTTP module restores the selected target scheme omitted by the
  upstream helper, then delegates `request`/`get` to native HTTP or HTTPS.
  The resulting calls use worker-local governed Agents.
  The documented `http.client.request.created` diagnostics channel admits the
  request and uses the public `setHeader` API only for missing Authorization.
  The Agent's documented asynchronous `createConnection` hook defers dialing
  until admission, pins addresses, and rejects other destinations. Request,
  response and credential rules/budgets share `boundary.mjs` with Undici.
  Wire-differential tests against native HTTP and native HTTPS preserve casing
  and whitespace on every original header. No global request/fetch function
  or private Agent method is patched.
- These Node diagnostics channels are experimental. Qualification is therefore
  runtime-pinned in `manifest.json`, not extrapolated to other Node versions.
  Only the pinned helper's construction-time header objects/default Agent are
  admitted by this audit, not arbitrary Node programs, custom agents,
  `agent:false`, or later header mutations.
- HTTPS routing is a declared transport adaptation, not untouched upstream
  execution. An explicit different URL, route or protocol is rejected rather
  than upgraded or redirected. The helper's bracketed IPv6 hostname behavior
  remains `upstream-raw-ipv6-host`, pending separate qualification.
- `dns-rebinding-protection`: only explicit `omit`, with **no credential in
  that worker**, on loopback HTTP(S). Host/Origin test headers remain unchanged
  (the pinned scenario uses HTTP Origin strings even for an HTTPS target);
  the real destination and DNS answers stay pinned. Credential-bearing Host
  mismatches remain forbidden. HTTP 401/WWW-Authenticate produces
  `dns-authentication-required`; a missing successful valid-Host control
  produces `dns-positive-control-unavailable`. These runs remain blocked and
  emit no potentially misleading official successes. For admitted controls,
  original positive and negative check results are retained unchanged.

Readiness lists the actual conditional blockers for the given target, intentions
and runtime. Blocked IDs remain coverage debt; no official checks are invented.
Future pins, other transports, request implementations, and arbitrary plugin
code are not supported by this audit.

Each dispatch enforces exact origin/path/Host and method admission, aggregate
attempt count, concurrency and response bytes. Redirects with Location are
refused, including same-origin redirects. DNS answers are all validated then
pinned for dialing. Explicit private-address admission permits private,
loopback and IPv6 unique-local addresses, not link-local, multicast or unspecified
addresses. Response headers are capped at 16 KiB. Limits in configuration may
only lower the defaults above. `manifest.json.limits` is the shared owner of
those maxima; `responseHeaderBytes` owns the header bound. JSON schemas validate
shape, and hosts must enforce maxima from the embedded trusted manifest.
Install/pack each have a 120-second/1-MiB output
bound; those setup bounds are additional to the scenario-run deadline.
Compressed responses are currently refused: limiting wire bytes alone would
not bound fetch's subsequent decompression. Authentication refresh remains
outside this worker's empty-environment contract.

The parent drains and bounds worker stdout/stderr without relaying or saving
it, terminates cancelled/timed-out workers, and atomically persists only accepted
evidence. A boundary failure discards that scenario's evidence and records a
blocked reason; it never changes an upstream failure into a success or N/A.
Completed scenario checks retain every original field and status.
If HTTP 401/403 follows a credential the adapter **actually added**, it records
`positive-credential-denied` in `blockedScenarios` and preserves safe original
checks. Such a scenario may therefore appear in **both** arrays: these are
observations with prerequisite debt, not protocol credit. The run is incomplete.
Every blocked record requires typed `executionState`: `notStarted` means its
upstream invocation was not admitted and **must not** have a checks record;
`partial` means it was admitted but cannot establish completed-run credit.
Only `partial` may overlap `scenarios`, and it may also have no safe checks.
The coordinator acknowledges the worker's start gate before invocation; state
comes from that handshake and execution branches, never from parsing reason text.
Readiness-only blockers are always `notStarted`.
Explicit empty/wrong Authorization and `omit` requests do not create that
positive-credential debt. Unsafe reflected credentials still withhold check bytes.

Known credentials are checked before persistence in response headers/bodies,
worker output and serialized checks: literal, `JSON.stringify`-escaped,
`encodeURIComponent`, base64 and base64url forms. Streaming checks span chunks.
Explicit test Authorization values are also tracked in the worker. This is
**not** detection of arbitrary encodings, transformations or unknown secrets,
including arbitrary JSON Unicode escapes, alternate percent-escape casing,
or base64 encodings of larger messages containing a credential.
Worker isolation is not an OS sandbox. Run the trusted pinned package in a
disposable least-privilege host when stronger filesystem/network isolation is
required.

## Readiness and evidence contract for host integration

Readiness invokes only the pinned scenario metadata lookup, never a target.
It iterates the existing pin instead of maintaining another scenario inventory.
Each entry includes the original upstream description/source, immutable source
authority, and bounded prerequisite classification. Known catalog-list cases
are capability-conditional; named tool/prompt/resource/input-required fixtures
are fixture-dependent. The input-required unsupported-methods probe is generic:
it checks list-method responses, without a named fixture. Unreviewed
classifications remain **unresolved**, with
their complete original implementation requirements attached. This is not an
exhaustive fixture matcher or automatic applicability decision. Missing fixtures
are missing evidence, not normative N/A or proof of a provider defect.

For this pin, the bounded audit identifies 30 fixture-dependent, five
capability-conditional, and one generic scenario. The 14 unresolved prerequisite
classifications are the ten `tasks-*` entries, `sep-2164-resource-not-found`,
`dns-rebinding-protection`, `http-header-validation`, and
`http-custom-header-server-validation`. Their request-path qualification does not
complete their fixture-prerequisite classification. These counts are descriptive, not another requirement
inventory or an applicability override.

Adapted execution emits the existing
`mcpval.official-conformance-evidence` fields with **documentSchemaVersion
`2.0.0`**, plus the `adapter` object defined in `adapter.schema.json`.
Readiness instead emits `mcpval.official-conformance-adapter-readiness` v1,
with `adapter` descriptor, `requirementSet`, `prerequisites`,
`unsupportedScenarios`, `state`, `exitCode`, nullable `reason`, and the required
`targetContacted: false`. `readiness.schema.json` defines that metadata-only
contract, reusing the evidence schema's prerequisite and identity fields.
Readiness describes requirements; it does not claim fixtures exist or convert
missing named fixtures to normative N/A.

The descriptor's code hash is SHA-256 over compact JSON
`[{ "path": manifest.codeFiles[i], "sha256": SHA256(fileBytes) }, ...]`
in manifest order. Lock and manifest hashes cover their exact file bytes.
These hashes describe the actual adaptation separately from the upstream pin.
They are not self-authenticating: the host must compare them with its own
shipped, trusted revision and preserve the separate adapted lane.
When a CA reference is applied, its exact bytes' SHA-256 is recorded using the
existing sanitized config argument placeholder:
`<nonsecret-config;caCertificateSha256=...>`. No CA path, PEM, private key or new
descriptor field is emitted. Readiness never applies CA trust or contacts a target.

Core registers adapter revisions 1.0.1 and 1.0.2; the importer accepts their explicitly
attributed v2 evidence, and the CLI embeds the assets for opt-in
`validate --collect-conformance`. Original v1 import remains a distinct path.
See the [supported execution and import paths](../../docs/OfficialConformanceAndExtensions.md#supported-execution-and-import-paths).
Completeness still depends on target fixtures, transport/runtime qualification,
credential intentions, and actual evidence. Partial evidence remains attributable.

## Focused verification

Revision 1.0.2 makes DNS host/intention restrictions declarative in the manifest
so offline CLI feasibility and adapter dispatch consume the same boundary.
It also launches npm's verified distribution JavaScript entrypoint with the
current Node executable, never by directly spawning a Windows `.cmd` file or
constructing a shell command. Existing 1.0.1 evidence retains its original
identity and remains importable. Source-level Windows launcher corrections
are not a substitute for the supported-runtime Windows package-setup receipt.

```sh
bash scripts/conformance-adapter/test.sh
```

This restores the canonical lock into a private directory under the current
working directory, runs owned-loopback adapter tests plus existing companion
tests, then removes that directory. No enterprise or external live target is
contacted. Package downloads are the only external setup traffic.
Run the qualification suite on Node 24.19.0; broader raw-HTTP runtime support
requires new owned-target evidence and an explicit manifest update.
