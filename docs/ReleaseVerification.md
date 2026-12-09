# Release Verification

The stable required **Build & Test** check aggregates the qualification jobs.
The core build waits for Windows supervision; PR mutation waits until ordinary
tests, CodeQL, packaging and every standalone/clean-install smoke matrix pass.
A smoke failure therefore prevents mutation from starting. The final required
check rejects unexpected skipped, cancelled or failed prerequisites rather than
mistaking a skipped mutation job for merge readiness.

Cancellation qualification requires exit 124 and the complete atomic report
bundle, not merely a nonzero exit. A real-process control delays terminal output
after cancellation to verify that artifact persistence survives beyond the
command library's default two-second termination window. A blocked-output
control verifies that the validation host still terminates within its bounded
shutdown window instead of hanging indefinitely.

The saved-assessment integration tests await process and stream closure before
removing their owned workspaces. Failed-test teardown requests cancellation and
waits for closure; transient filesystem cleanup errors have bounded retries.
Cleanup cannot replace the original test diagnostic or turn a failed assertion
into a pass. These controls do not change production deadlines or release gates.
The initial target-audit wait shares the existing 60-second test deadline so
launcher startup is not misclassified as a cancellation failure. The separate
post-cancellation journal wait remains ten seconds. A controlled delayed-start
case verifies readiness is observed before cancellation is requested.

Saved-workflow functional fixtures use a 30-second execution budget within the
existing 60-second test deadline, instead of inheriting the ten-second budget
for a single operator assertion. A six-operation delayed-success control
exceeds that old budget and still requires complete ownership, verification,
cleanup and report evidence. The dedicated timeout case retains its one-second
execution limit and must still fail with no further dispatch.

Packed-install qualification runs the complete serial SDK suite under a
15-minute outer limit. Individual test deadlines, cancellation checks, output
bounds and failure handling remain enforced. The previous five-minute aggregate
cap could terminate a healthy run before its final test on hosted macOS.
These are test-harness budgets, not changes to production timeout defaults or
permission to retry failed assertions.

The one-second workload-deadline smoke does not assume that a hosted runner can
start a measured request before expiry. It requires timed-out/incomplete
evidence, no successful measurements, conserved unstarted/unconfirmed counts,
and target-side calls bounded by the recorded attempts. Deterministic
clock-controlled tests cover expiry during discovery, after warm-up and after
the first measured call. An actual-CLI slow-warm-up control also requires zero
measured requests with incomplete evidence. Neither a skipped request nor
warm-up earns pass credit.

PR package artifacts are unpublished candidates scoped to their workflow run.
A mutation failure neither reserves a tag nor consumes the candidate version;
fixes can reuse that unpublished version. Publication requires main-branch
release admission and successful final qualification. Publication jobs explicitly
check their direct prerequisites so main's intentional mutation skip does not
propagate into a skipped release, while failures and cancellations still block it.
These checks name each direct prerequisite explicitly: GitHub's job-level
`needs.*.result` wildcard also includes indirect ancestors, unlike the step
context, and would incorrectly reject main's intentionally skipped mutation.

When a same-version workflow repair is merged after qualification but before
publication, retain the unpublished version. The same-version main push performs
qualification only. After that succeeds, an authorized operator can dispatch
**Build & Release** on `main` with `publish: true` to qualify and publish the
candidate without rerunning mutation. Rerunning the old workflow run does not
apply the repaired workflow.

Every published artifact must identify the same exact version from `Directory.Build.props` and originate from the same tested commit.

## Qualification is not publication

Pull requests, same-version pushes to `main`, and manual runs with the default
`publish: false` perform qualification and package preparation only.

A reviewed version increase in `Directory.Build.props` is release intent:
merging it into `main` starts qualification and then publication in the same
`Build & Release` run. The workflow compares the new version with the previous
main revision from the push event. Missing history, invalid previous versions
and version rollback fail explicitly rather than guessing release intent.
Reviewers must approve the version and release notes before merging such a PR.

An explicitly authorized manual run on `main` with `publish: true` remains
available for retries. Mutation runs in the required **Build & Test** PR check;
branch protection requires that check against an up-to-date branch before merge.
Pushes to `main` and manual runs, including publication retries, do not repeat
mutation. They rely on the protected PR qualification, not fresh mutation
evidence; bypassing the protected PR path is not qualified by this policy.
Both publication routes still require Windows supervision,
report quality, package matrices and clean installs before immutable tag
reservation. Protected `NuGet`, `Npm` and `Ghcr` environment approvals and
byte-aware retry checks remain required. Other branches cannot publish.

Choose a version greater than every reserved or published immutable version.
An existing version is never overwritten. The duplicate-tag guard remains
defense in depth, not the mechanism for opting out of publication.

## Candidate operator journey

The candidate is not a published release. Keep published and candidate installs
separate, pin their exact bytes/source revisions, and do not infer publication
from `--version` alone. The approved candidate version is `3.3.1`; older local
rehearsals printed `3.2.0` or `3.3.0`. Do not upload rehearsal bytes under the existing
immutable registry version.

### Install and switch explicitly

Prerequisites: .NET 8 for the NuGet tool, or a supported standalone binary;
Node 24.19.x through 24.x for the current npm wrapper. Native CLI validation
does not require Node. Node is needed for the owned JavaScript fixture and
for optional official collection under its separately qualified runtime.

The following POSIX-shell example preserves the published installation.
Set `CANDIDATE_FEED` to an absolute directory containing the reviewed candidate
NuGet package and `WRAPPER_TGZ` to the matching reviewed npm archive:

```bash
dotnet tool install McpVal --tool-path ./published-cli --version 3.2.0
./published-cli/mcpval --version

mkdir -p ./candidate
cat > ./candidate/NuGet.Config <<EOF
<configuration><packageSources><clear />
<add key="reviewed-candidate" value="$CANDIDATE_FEED" />
</packageSources></configuration>
EOF
NUGET_PACKAGES="$PWD/candidate/cache" dotnet tool install McpVal \
  --tool-path ./candidate/tool --version 3.3.1 \
  --configfile ./candidate/NuGet.Config
npm install --prefix ./candidate/wrapper --ignore-scripts "$WRAPPER_TGZ"
export MCPVAL_CLI_PATH="$PWD/candidate/tool/mcpval"
"$MCPVAL_CLI_PATH" config-schema --commands
"$MCPVAL_CLI_PATH" config-schema
```

Use an XML-safe feed path, or create the equivalent NuGet source with your
package manager. The explicit local-only feed and empty cache prevent an
already-cached package from substituting for the candidate. Verify archive
hashes against the candidate receipt before installing. After publication is
independently verified, install the same version from the public registries:

```bash
dotnet tool update --global McpVal --version 3.3.1
npm install --global mcpval-localmcp@3.3.1
```

Configure the MCP host to launch the installed candidate wrapper, with
`MCPVAL_CLI_PATH` set to the absolute candidate executable. Installing the npm
package does not install the CLI. Keep the two package sources paired.
Upgrade both for new capabilities. An older same-major wrapper can continue
using commands its manifest admits, but does not acquire new tool inputs merely
because the CLI supports them. Cross-major compatibility is not implied.

### Choose the route and decision

| Operator task | Supported route | Decision and prerequisites |
| --- | --- | --- |
| First inspection | CLI `--assurance inventory` in default Safe mode | No active tool execution; incomplete independent assurance is expected |
| Authenticated assessment | CLI plus environment `tokenRef` in [Quick Start](../QUICKSTART.md#3-validate-an-authenticated-server) | No credential in argv/config values; noninteractive CI needs provisioned credentials |
| Approved active diagnostics | Candidate CLI `--assurance native --mode standard` | Inspect native status, independent findings and host policy; native satisfaction alone does not override a failed policy |
| Reviewed local server | CLI `validate` or `health-check` with the exact reviewed STDIO command | Executes local code with caller privileges; `discover` is HTTP-only |
| Saved read-only check | [Runnable owned check](AssessmentIntegration.md#runnable-owned-check), balanced policy | Matching first run `0`; wrong value or incomplete assertion blocked by policy `1`; invalid configuration `64` |
| GitHub Action | Matching action source plus reviewed package; `config-file`, explicit `assurance` and `mode` | Inspect `exit-code`, `policy-passed`, `artifact-state` and `result-path`; artifact publication is not assessment success |
| Approved active agent call | Local STDIO wrapper with an operator-provisioned HTTPS context | No arbitrary native STDIO context or agent-controlled execution mode; credentials use endpoint-bound aliases |
| Read retained evidence | Wrapper `resources/read` on an issued artifact URI, or CLI offline `report` | Verifies retained evidence without a target call; reading does not renew or consume execution approval |
| Rerun after correction | CLI/CI with the original private configuration, or a fresh approved wrapper context | Do not reuse a consumed context/run ID; do not execute redacted public result configuration |

For a remote operator-owned target, set `MCP_TARGET` to its exact HTTPS endpoint:

```bash
"$MCPVAL_CLI_PATH" validate --server "$MCP_TARGET" --assurance inventory \
  --output ./candidate/inventory
"$MCPVAL_CLI_PATH" validate --server "$MCP_TARGET" --config ./auth.json \
  --access authenticated --assurance native --mode standard \
  --output ./candidate/native
```

The second command is active work and requires explicit target approval.
For automated saved checks, follow the private configuration recipe rather
than treating these generic diagnostics as a business assertion.

**Exit `1` is a host decision, not a synonym for a target violation.** Read
`policyDecision.reasons`, `blockingClaimIds` and the referenced claim outcome:
`violated` means an observed assertion mismatch; `incomplete` means the needed
completion was not established. The report's leading action links to that
claim. Authentication, runtime and cancellation exits retain their documented
precedence. CLI, Action and wrapper must preserve the same canonical outcome.

### Migrate evidence without rewriting history

Keep the published package and its original result for audit. Render it with
the candidate without contacting the target:

```bash
"$MCPVAL_CLI_PATH" report --input "$PUBLISHED_RESULT" --format html \
  --output ./candidate/historical.html
"$MCPVAL_CLI_PATH" validate --server "$MCP_TARGET" --assurance inventory \
  --baseline "$PUBLISHED_RESULT" --output ./candidate/comparison
```

The second command is a new assessment, not offline reading. A representative
published 3.2.0 result (schema 3.8.0) is readable, but its old profile revision
and absent material-scope identity cannot establish a comparable new baseline.
Expect exit `1`, `baselineComparison.isComparable: false`, a reason and retained
current artifacts, not silent resolution or a request to edit historical JSON.
Establish a new approved baseline under the candidate only after examining
its selected outcome and exact required assertion claims.

### Version recommendation and channel reconciliation

**Approved target: 3.3.1, pending final release qualification and publication.**
This version was explicitly selected for the reviewed fixes and opt-in
assessment/workload additions. Published 3.3.0 remains immutable.
Exact-candidate tests and hosted checks, not the historical comparison below,
govern this release decision.

**Historical 3.3.0 versus 3.2.0 compatibility evidence:**
Release size alone does not require a major version. The installed comparison
against published 3.2.0 preserves all five commands and 101 parser-facing option
contracts, including aliases, arity, defaults and secrecy. All 191 existing
configuration properties remain with their types, enum values and required
fields; the candidate exports 194 properties.

The new native profile and result assertions are opt-in. The result schema's
3.9.0 additions retain the historical 3.8.0 reader. Published-wrapper health,
Safe inventory and retained-resource reads also passed with the candidate CLI;
new wrapper capabilities still require its matching update. These observations
support a minor release, not a claim that every consumer or setting was tested.

There are intentional corrective behavior changes, not a zero-migration promise.
Eleven schema admission constraints now bound retry/timeout values or reject
formerly inert workload/execution settings. Corrected verdicts, exact claim
identities and suppression matching can change CI outcomes. The published
baseline comparator already required matching profile revisions; new results
also require recorded target/protocol/material-scope identity. Never reproduce
false passes or invent missing identity merely to make an old baseline compare.
The migration table below is required release guidance. Any subsequently
demonstrated removal of a supported public contract must be repaired or trigger
a new version decision before publication.

Unavailable catalog pages and unobserved error/recovery probes now retain
incomplete evidence rather than inventing target failures. For example, an
owned persistent-503 or authentication-required native assessment under an
exhausted request budget returns incomplete exit `2`, not a framework error or
an error-handling violation. This changes incorrect prior conclusions, not
the meaning of the existing exit codes. A connection reset that prevents
bootstrap remains target-unavailable exit `75`.

| Consumer | Concrete migration |
| --- | --- |
| CLI | Select the assessment explicitly; `native` was unavailable in published 3.2.0. A previously ignored average-latency limit now gates completed catalog measurements. |
| Private config | For example, `testExecution.continueOnFailure: false` is rejected rather than silently ignored; restore the supported default and use the documented scope controls. An explicit `responseTimeThresholdMs: 1000` now enforces the inclusive average catalog limit. Keep assertion/arguments private; redacted result configuration cannot replace them. |
| Baseline automation | Archive 3.2.0 evidence; establish a new comparable baseline. Do not manufacture new scope hashes or carry old claim IDs into suppression rules. Component selectors now use exact case, so a waiver for `getfile` does not match `GetFile`. |
| Artifact readers | Read schema version separately from package version. Handle optional native and blocker fields; absent historical attribution remains unknown. Exit `1` requires typed reason inspection. |
| Action | Pin the matching action revision and CLI package; keep artifact publication separate from policy success. Use a protected secret input/environment, not a token embedded in config. |
| Wrapper | Upgrade CLI and wrapper together. Reprovision operator-owned contexts for the intended version/configuration; resource references never become permission to rerun. |

Observed on 2026-12-02: GitHub's latest release is v3.1.0, while NuGet and npm
publish 3.2.0. The NuGet 3.2.0 archive identifies source `164bda7`; these are not
the candidate bytes. Preserve existing packages, tags, signatures and digests.
The immutable v3.2.0 tag and npm's published SLSA provenance also identify
`164bda7`; the npm provenance subject digest matches the downloaded archive.
Its referenced Actions run `46465673406` returned HTTP 404 during this review.
That missing history does not establish which publication job failed or why
GitHub has no corresponding release. Preserve the registry provenance and
digest ledger; do not reconstruct an unavailable workflow receipt.

Before publication:

1. Reconcile the historical 3.2.0 channel ledger from original build artifacts,
   immutable tag/source and registry provenance. Do not attach rebuilt
   candidate binaries to a historical release or republish 3.2.0.
2. Synchronize the approved version from `Directory.Build.props`, then qualify
   those **new versioned bytes** on all supported platforms. Historical
   same-version rehearsals are not that proof.
3. Complete exact-head protected checks and the entire package/install workflow
   before merging. Merging this approved version increase starts release
   processing automatically; same-version merges do not publish.
4. Approve the protected deployment environments when requested, then verify
   GitHub, NuGet, npm and required distribution manifests independently.
   Use manual `publish: true` on the same source revision for an authorized retry.
   Update stable aliases only under the existing release workflow.
5. If any channel fails or is indexing, report the partial state and follow the
   byte-aware retry rules below; never overwrite a mismatching immutable asset.

**Release gate: NO-GO** until the versioned candidate, hosted checks, required
approvals and channel reconciliation are complete. This is separate from the
local journey's passing controls. Independently operated HTTPS/authorization
evidence remains necessary for claims about those deployments, not something
inferred from owned fixture tests.

### Independent and deferred sessions

The following are acceptance protocols, not completed tests. Formal human
screen-reader and comprehension studies are deferred and are **not blockers
for the next scoped CLI/local-MCP release**. Automated accessibility, keyboard,
reflow, visual inspection, report parity and supported print checks remain
required. Do not claim full WCAG conformance, native screen-reader acceptance
or independently validated usability. The existing
[acceptance handoff](AssessmentIntegration.md#independent-pilot-and-acceptance-handoff)
remains available for subsequent qualification.

1. **Authenticated HTTPS and agent pilot.** A target owner approves the exact
   HTTPS endpoint, read-only operation/arguments, protocol, request/time limits
   and expected scalar. The operator provisions a least-privileged credential,
   valid TLS trust, a private native config and a fresh wrapper context outside
   the untrusted workspace. Follow the CLI health/native commands above, then
   the wrapper's [context invocation](../mcpval-mcp/README.md#single-use-operator-approved-contexts).
   Observe matching, wrong, missing-completion and recovery cases. Verify
   identical claim/outcome/policy facts in CLI JSON, Action artifacts and wrapper
   `structuredContent`, and no new target traffic during retained-resource reads.
   Record consent, source/package hashes, redacted request audit, context-use
   outcome, artifact digests and any assistance required. A second use of the
   consumed context must be rejected; a legitimate rerun requires a fresh one.
2. **Screen-reader and keyboard session.** A reviewer uses VoiceOver/Safari or
   NVDA/Firefox with the retained pass, failed, incomplete and dense reports.
   Without a mouse, locate target/job, decision, reason, current action and exact
   evidence; open/close supporting disclosures and return to the action.
   Repeat at 200% zoom and narrow reflow. Record browser/assistive-technology
   versions, focus/reading-order failures, inaccessible names and completion
   without assistance. Check print as a separate task; do not claim tagged PDF.
3. **Comprehension session.** A maintainer unfamiliar with the implementation
   follows installation and authentication docs, saves one check, introduces
   an owned wrong value, and recovers using the unchanged private config.
   Ask them to explain why an incomplete assertion can yield exit `1`, why
   native satisfaction is not full conformance, and why evidence read access
   does not authorize reruns. Retain the first point of confusion, corrections
   needed and their unprompted explanation, not merely a satisfaction score.

An owned loopback HTTP credential-reference check is not a substitute for the
first pilot's HTTPS trust and independent operator boundary. Likewise, one
bounded deadline test is not a production soak, and repository-authored labels
are not independent AI-safety calibration holdouts. Qualification claims must
name the exercised boundary and leave these wider claims pending.

## Standalone binaries

1. Download the binary, `SHA256SUMS.txt`, its `.sig`, `.pem`, and `.sigstore.json` files from the GitHub release.
2. Verify bytes:

```bash
sha256sum --check SHA256SUMS.txt
```

1. Verify the Sigstore bundle and certificate identity:

```bash
cosign verify-blob mcpval-linux-x64 \
  --bundle mcpval-linux-x64.sigstore.json \
  --certificate-identity-regexp 'github.com/navalerakesh/mcp-validation-security' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

1. Verify GitHub build provenance:

```bash
gh attestation verify mcpval-linux-x64 --repo navalerakesh/mcp-validation-security
./mcpval-linux-x64 --version
```

## NuGet and npm

NuGet and npm packages, channel-specific checksum files, SPDX SBOMs, Sigstore bundles, signatures, and certificates are durable GitHub Release assets. GitHub attestations bind each package archive to the workflow commit. npm publication additionally uses registry provenance.

### Artifact subjects are not interchangeable

New distribution manifests add explicit artifact subjects while retaining
`documentVersion: "1.0.0"` and the existing channel digest meanings:

| Record | Artifact bytes |
| --- | --- |
| `channels.nuget.sha256` and `channels.nuget.registryArtifact.sha256` | NuGet.org repository-signed archive from the recorded registry URL |
| `channels.nuget.releaseArtifact.sha256` | Pre-publication GitHub Release archive; matches its entry in `mcpval.nuget.SHA256SUMS.txt` and `SHA256SUMS.txt` |
| `channels.npm.sha256` and `channels.npm.releaseArtifact.sha256` | Identical registry and GitHub Release tarball; matches both applicable checksum files |

Each release subject names its file, source URL, representation and checksum
file. NuGet.org repository signing changes the archive bytes; its digest is not
the pre-publication digest. The existing NuGet publication owner verifies the
repository signature and compares extracted payloads, excluding only
`.signature.p7s`, before emitting the registry digest. The release job retains
that exact verified archive separately from release assets. It checks artifact
records before signing and checks package signatures/provenance before creating
the GitHub Release. It does not replace the pre-publication archive or its checksum.

**Historical clarification (3.3.0, source `807f7c71c896f1605a1f8cfeaad383043eb5325f`):**
the NuGet.org archive SHA-256 is
`edd1b133953b4edb8eaa5c09a64a0d9e3113e42ffd158c18167a0d4d56a4694b`,
matching `channels.nuget.sha256`. The GitHub Release archive SHA-256 is
`4378a609b72a96f9f606cdd3f892c07711f048b40f2fad0a4398f066df812805`,
matching the channel checksum. Non-signature ZIP entries agree; the registry
archive additionally contains `.signature.p7s`. These are distinct artifact
subjects, not evidence of tampering or an incorrect registry digest.
This documentation corrects the previously ambiguous comparison; no historical
manifest, checksum, signature, tag or package is changed.

On 2026-12-05, per-subject verification of these immutable 3.3.0 artifacts passed:
Cosign 2.6.3 verified the manifest and GitHub NuGet/npm archive bundles against
the exact `ci.yml@refs/heads/main` identity and GitHub Actions OIDC issuer;
`gh attestation verify` bound both package archives and the repository-signed
NuGet archive to source `807f7c71c896f1605a1f8cfeaad383043eb5325f`;
`dotnet nuget verify --all` verified the NuGet repository signature. A mismatched
workflow-identity control was rejected. This does not establish a SLSA level,
container verification, or assessment correctness, and it does not add the new
subject fields to the historical manifest.

The new verifier requires explicit subjects and fails closed for historical
manifests without them rather than manufacturing missing evidence. Existing
manifest readers retain the same version and channel fields; the new fields are
additive. Reading a historical manifest is separate from admitting it through
the stricter verification gate. Historical releases require separately reviewed
verification of their original per-subject evidence, not automatic admission
through the new verifier.

The new registry-evidence handoff applies to runs started with this workflow
revision. Re-running failed jobs preserves the original run's workflow revision
and successful jobs; it does not retrofit the evidence-upload step into an older
run. If a publication job has no retained `nuget-repository-signed-evidence`
artifact (including expired evidence), its download fails before release
publication. Do not bypass that failure or substitute rebuilt bytes. Start a
new, explicitly authorized run with the updated workflow and a new version when
the source revision changes. Existing immutable-version/source checks and
byte-aware retry verification still apply; this is not a backfill mechanism for
pre-change runs or historical manifests.

### Verify before installation

Use the verifier from an independently trusted source checkout. Supply the
expected version and full source commit from reviewed release intent, not from
the unverified manifest. Required tools: Node, `gh` 2.89.0 or newer, Cosign and the pinned .NET
SDK. GitHub attestation verification needs GitHub access; Sigstore verification
needs its trust/transparency services and NuGet verification needs its certificate
trust environment. Unavailable or rejected evidence stops verification.

CLI compatibility was checked on 2026-12-05 against installed `gh` 2.89.0 and its
[pinned flag definitions](https://github.com/cli/cli/blob/b62671151b7c98852b7023dd672f5092d1c9dab0/pkg/cmd/attestation/verify/verify.go):
`--cert-identity`, `--cert-oidc-issuer`, `--source-digest` and `--source-ref`.
2.89.0 is the reviewed minimum, not a claim about the first supporting release.
At the reviewed runner-image revision, [Ubuntu 26.04](https://github.com/actions/runner-images/blob/237b61eac51a84fe74d93db2fa0b93a812d3803d/images/ubuntu/Ubuntu2604-Readme.md)
ships `gh` 2.105.0 and [Ubuntu 24.04](https://github.com/actions/runner-images/blob/237b61eac51a84fe74d93db2fa0b93a812d3803d/images/ubuntu/Ubuntu2404-Readme.md)
ships 2.106.0, both above that minimum. The moving `ubuntu-latest` label is not
a permanent tool-version guarantee; unsupported flags fail verification rather
than weakening identity or source checks. These compatibility checks do not
establish successful live cryptographic verification.

For a release with the explicit subject contract:

```bash
set -euo pipefail
: "${VERSION:?Set the independently reviewed exact version}"
: "${SOURCE_COMMIT:?Set the independently reviewed full source commit}"
REPOSITORY=navalerakesh/mcp-validation-security
mkdir ./release-evidence ./registry-evidence
gh release download "v$VERSION" --repo "$REPOSITORY" --dir ./release-evidence
registry_version=$(printf '%s' "$VERSION" | tr '[:upper:]' '[:lower:]')
curl --fail --silent --show-error \
  "https://api.nuget.org/v3-flatcontainer/mcpval/$registry_version/mcpval.$registry_version.nupkg" \
  --output "./registry-evidence/McpVal.$VERSION.nupkg"
node scripts/verify-distribution-manifest.mjs ./release-evidence \
  "./registry-evidence/McpVal.$VERSION.nupkg" "$VERSION" "$SOURCE_COMMIT" "$REPOSITORY"
```

The verifier checks bytes against every release checksum, both package channel
checksums and manifest records. It verifies the manifest and release package
Sigstore bundles with the **exact** identity
`https://github.com/OWNER/REPO/.github/workflows/ci.yml@refs/heads/main`
and issuer `https://token.actions.githubusercontent.com`. GitHub package
attestations must match that identity/issuer, the expected source commit and
`refs/heads/main`, including the separate repository-signed NuGet subject.
`dotnet nuget verify --all` remains the repository-signature verifier.
No new signing system is introduced.

`--records-only` is an internal pre-signing consistency check, **not installation
admission**. It explicitly reports signatures unverified. Missing files, missing
subjects, changed bytes, conflicting digests, duplicate checksum entries, wrong
source identity and failed/unavailable verification are not successful evidence.

Evidence must be regular files with no symlink components. Hashing uses 64 KiB
chunks and caches digests only within one verification run; repeated checksum
references do not reread the archive. Limits are 128 MiB per artifact, 1 GiB
aggregate unique-file bytes, 64 unique files, 64 entries per checksum file and
96 entries across checksum files. Manifest/checksum text and each Sigstore
bundle are capped at 1 MiB. These limits leave headroom above the observed 3.3.0
release's 21 non-signature assets (363,634,709 bytes total, largest 39,833,616
bytes), plus its separate registry archive. Exceeding a limit requires reviewed
changes, not an unbounded verifier override.

Install the verified bytes, not newly resolved registry archives. Use new empty
tool/cache directories and a local-only NuGet source:

```bash
test ! -e ./verified-tool && test ! -e ./verified-cache && test ! -e ./verified-wrapper
printf '<configuration><packageSources><clear /></packageSources></configuration>\n' \
  > ./verified-nuget.config
dotnet nuget add source "$PWD/registry-evidence" --name verified \
  --configfile ./verified-nuget.config
NUGET_PACKAGES="$PWD/verified-cache" dotnet tool install McpVal \
  --tool-path ./verified-tool --version "$VERSION" --configfile ./verified-nuget.config
npm install --prefix ./verified-wrapper --ignore-scripts \
  "./release-evidence/mcpval-localmcp-$VERSION.tgz"
```

This verifies the wrapper archive, not all transitively installed dependencies.
For registry npm installations, the existing registry provenance check remains
required; install with scripts disabled before auditing and do not execute on
failure:

```bash
npm audit signatures
npm view "mcpval-localmcp@$VERSION" dist.shasum dist.integrity
```

## Container

GHCR images include OCI SBOM and provenance attestations. Pin deployments by digest:

```bash
docker pull ghcr.io/navalerakesh/mcp-validation-security:VERSION
docker inspect --format '{{index .RepoDigests 0}}' ghcr.io/navalerakesh/mcp-validation-security:VERSION
docker run --rm ghcr.io/navalerakesh/mcp-validation-security:VERSION --version

digest=$(docker inspect --format '{{index .RepoDigests 0}}' ghcr.io/navalerakesh/mcp-validation-security:VERSION)
cosign verify "$digest" \
  --certificate-identity-regexp 'github.com/navalerakesh/mcp-validation-security' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
cosign verify-attestation "$digest" --type spdxjson \
  --certificate-identity-regexp 'github.com/navalerakesh/mcp-validation-security' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
gh attestation verify "oci://$digest" --repo navalerakesh/mcp-validation-security
```

From a matching source checkout, run the same container smoke used by CI:

```bash
scripts/smoke-distribution.sh --version VERSION --container IMAGE_OR_DIGEST
```

This checks the exact version and renders the repository's public-only signed fixture into an actual HTML report, with networking and additional capabilities disabled. It uses the image's default user and cleans up its own container and copied report. A version-only check does not exercise report dependencies.

The pinned runtime uses the globalization-capable `jammy-chiseled-extra` variant because canonical artifact formatting requires ICU. The smaller plain chiseled variant is for globalization-invariant applications; changing report culture to hide a missing runtime dependency is not an equivalent fix. See the [official .NET image guidance](https://learn.microsoft.com/en-us/dotnet/core/docker/container-images), reviewed at [source revision d577c6a](https://github.com/dotnet/docs/blob/d577c6a3de6a4422bfd5fb1b52fec9b100452ba4/docs/core/docker/container-images.md).

Stable releases update `latest`, major, and minor Action tags. Prerelease versions publish to the `preview` npm/container channel and do not move stable Action tags.

`DISTRIBUTION-MANIFEST.json` binds the exact version and source commit to
explicit package subjects, the pushed OCI digest, and the release-asset checksum
file. Run the package verifier above first, then compare the independently
verified container digest:

```bash
test "${digest#*@}" = \
  "$(jq -r '.channels.container.digest' ./release-evidence/DISTRIBUTION-MANIFEST.json)"
```

Publication retries are byte-aware: existing npm archives must match the staged SHA-1, and existing NuGet payloads must match after excluding NuGet.org's repository signature. A mismatch aborts rather than overwriting. Container tags are re-pushed only from the staged, checksummed image archive. To roll back, pin a previously verified immutable package version, standalone checksum, or OCI digest; stable mutable aliases are not rollback evidence.
