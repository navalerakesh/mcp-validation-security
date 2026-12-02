# Release Verification

The required **Build & Test** job waits for Windows native supervision and SDK/CLI integration qualification before starting its expensive build/mutation work. A failed Windows prerequisite explicitly fails Build & Test rather than leaving a skipped check that could be mistaken for merge readiness.

Every published artifact must identify the same exact version from `Directory.Build.props` and originate from the same tested commit.

## Qualification is not publication

Pull requests, pushes to `main`, and manual runs with the default `publish: false`
perform qualification and package preparation only. They do not reserve release
tags, create GitHub releases, attest release packages, or publish registries.
This permits a reviewed merge without a version bump or publication.

Only an explicitly authorized manual `Build & Release` run on `main` with
`publish: true` admits release processing. It reruns the same qualification,
including Windows supervision, mutation, report quality, package matrices and
clean installs, before immutable tag reservation. Protected `NuGet`, `Npm` and
`Ghcr` environment approvals and byte-identical retry checks remain required.
Other branches cannot publish even when that input is true.

Before that separate publication run, choose an explicitly approved version
greater than every reserved or published immutable version. A merge-only change
does not authorize a new version, and an existing version is never overwritten.
The duplicate-tag guard remains defense in depth, not the mechanism for opting
out of publication.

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

After downloading the channel artifact bundle:

```bash
sha256sum --check mcpval.nuget.SHA256SUMS.txt
# or: sha256sum --check mcpval.npm.SHA256SUMS.txt
cosign verify-blob PACKAGE \
  --bundle PACKAGE.sigstore.json \
  --certificate-identity-regexp 'github.com/navalerakesh/mcp-validation-security' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
gh attestation verify PACKAGE --repo navalerakesh/mcp-validation-security
```

For npm, also inspect registry provenance:

```bash
npm audit signatures
npm view mcpval-localmcp@VERSION dist.shasum dist.integrity
```

Install packages into an empty location before use:

```bash
dotnet tool install McpVal --tool-path ./verified-tool --version VERSION
./verified-tool/mcpval --version

npm install mcpval-localmcp@VERSION
npx mcpval-localmcp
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

`DISTRIBUTION-MANIFEST.json` binds the exact version and source commit to the NuGet/npm package hashes, pushed OCI digest, and digest of the complete release-asset checksum file. Verify and recompute it before comparing channel values:

```bash
cosign verify-blob DISTRIBUTION-MANIFEST.json \
  --bundle DISTRIBUTION-MANIFEST.json.sigstore.json \
  --certificate-identity-regexp 'github.com/navalerakesh/mcp-validation-security' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com

test "$(sha256sum SHA256SUMS.txt | awk '{print $1}')" = \
  "$(jq -r '.channels.releaseAssets.checksumsSha256' DISTRIBUTION-MANIFEST.json)"
test "$(sha256sum McpVal.VERSION.nupkg | awk '{print $1}')" = \
  "$(jq -r '.channels.nuget.sha256' DISTRIBUTION-MANIFEST.json)"
test "$(sha256sum mcpval-localmcp-VERSION.tgz | awk '{print $1}')" = \
  "$(jq -r '.channels.npm.sha256' DISTRIBUTION-MANIFEST.json)"
test "$(jq -r '.version' DISTRIBUTION-MANIFEST.json)" = "VERSION"
test "$(jq -r '.sourceRevision' DISTRIBUTION-MANIFEST.json)" = "$(git rev-parse RELEASE_TAG^{commit})"
test "${digest#*@}" = "$(jq -r '.channels.container.digest' DISTRIBUTION-MANIFEST.json)"
```

Publication retries are byte-aware: existing npm archives must match the staged SHA-1, and existing NuGet payloads must match after excluding NuGet.org's repository signature. A mismatch aborts rather than overwriting. Container tags are re-pushed only from the staged, checksummed image archive. To roll back, pin a previously verified immutable package version, standalone checksum, or OCI digest; stable mutable aliases are not rollback evidence.
