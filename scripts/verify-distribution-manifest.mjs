import { createHash } from "node:crypto";
import { closeSync, constants, fstatSync, lstatSync, openSync, readSync } from "node:fs";
import { resolve, join, parse, sep } from "node:path";
import { pathToFileURL } from "node:url";
import { spawnSync } from "node:child_process";

function requireMatch(expected, actual, label) {
  if (expected !== actual) {
    throw new Error(`${label}: expected '${expected}', got '${actual ?? "missing"}'.`);
  }
}

const metadataLimit = 1024 * 1024;
const maxChecksumEntries = 64;
const maxTotalChecksumEntries = 96;

function regularFile(path) {
  const absolute = resolve(path);
  const root = parse(absolute).root;
  const parts = absolute.slice(root.length).split(sep);
  let current = root;
  for (const [index, part] of parts.entries()) {
    current = join(current, part);
    const info = lstatSync(current);
    if (info.isSymbolicLink() || (index === parts.length - 1 ? !info.isFile() : !info.isDirectory())) {
      throw new Error(`Distribution evidence requires regular files without symlinks: ${path}`);
    }
    if (index === parts.length - 1) return info;
  }
}

function sameFile(left, right) {
  return ["dev", "ino", "size", "mtimeMs", "ctimeMs"].every(key => left[key] === right[key]);
}

export function createEvidenceReader({
  maxFileBytes = 128 * 1024 * 1024, maxTotalBytes = 1024 * 1024 * 1024, maxFiles = 64,
} = {}) {
  const cache = new Map();
  let totalBytes = 0;
  function load(path, limit = maxFileBytes) {
    const absolute = resolve(path);
    const info = regularFile(absolute);
    if (info.size > Math.min(limit, maxFileBytes)) throw new Error(`Oversized distribution evidence: ${path}`);
    const cached = cache.get(absolute);
    if (cached) {
      if (!sameFile(info, cached.info)) throw new Error(`Distribution evidence changed during verification: ${path}`);
      return cached;
    }
    if (cache.size >= maxFiles) throw new Error("Distribution evidence exceeds the file-count budget.");
    if (totalBytes + info.size > maxTotalBytes) throw new Error("Distribution evidence exceeds the aggregate byte budget.");
    const fd = openSync(absolute, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
    try {
      const opened = fstatSync(fd);
      if (!opened.isFile() || !sameFile(info, opened)) throw new Error(`Distribution evidence changed during open: ${path}`);
      const hash = createHash("sha256");
      const buffer = Buffer.alloc(64 * 1024);
      const chunks = info.size <= metadataLimit ? [] : undefined;
      let bytes = 0;
      let length;
      while ((length = readSync(fd, buffer, 0, buffer.length, null)) > 0) {
        bytes += length;
        if (bytes > info.size || totalBytes + bytes > maxTotalBytes) {
          throw new Error(`Distribution evidence grew during verification: ${path}`);
        }
        hash.update(buffer.subarray(0, length));
        if (chunks) chunks.push(Buffer.from(buffer.subarray(0, length)));
      }
      if (bytes !== info.size || !sameFile(info, fstatSync(fd))) {
        throw new Error(`Distribution evidence changed during verification: ${path}`);
      }
      totalBytes += bytes;
      const result = { info, digest: hash.digest("hex"), content: chunks ? Buffer.concat(chunks) : undefined };
      cache.set(absolute, result);
      return result;
    } finally {
      closeSync(fd);
    }
  }
  return {
    sha256: path => load(path, parse(path).base.endsWith("SHA256SUMS.txt") ? metadataLimit : maxFileBytes).digest,
    readText: path => load(path, metadataLimit).content.toString("utf8"),
    assertUnchanged: (rehash = false) => {
      const fresh = rehash ? createEvidenceReader({ maxFileBytes, maxTotalBytes, maxFiles }) : undefined;
      for (const [path, original] of cache) {
        if (!sameFile(original.info, regularFile(path)) ||
            (fresh && fresh.sha256(path) !== original.digest)) {
          throw new Error(`Distribution evidence changed during verification: ${path}`);
        }
      }
    },
  };
}

export function verifyDistributionRecords({ directory, registryPackage, version, revision, repository }, evidence = createEvidenceReader()) {
  if (!/^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(version) ||
      !/^[a-f0-9]{40}$/.test(revision) ||
      !/^[A-Za-z0-9_-]+\/[A-Za-z0-9_.-]+$/.test(repository)) {
    throw new Error("Expected version, full source revision and owner/repository must be supplied independently.");
  }
  const { sha256, readText } = evidence;
  let totalChecksumEntries = 0;
  function checksums(name) {
    const records = new Map();
    const lines = readText(join(directory, name)).trimEnd().split("\n");
    totalChecksumEntries += lines.length;
    if (lines.length > maxChecksumEntries || totalChecksumEntries > maxTotalChecksumEntries) {
      throw new Error(`${name}: checksum entry count exceeds the verification budget.`);
    }
    for (const line of lines) {
      const match = /^([a-f0-9]{64}) [ *]([A-Za-z0-9][A-Za-z0-9._+-]*)$/.exec(line);
      if (!match || records.has(match[2])) throw new Error(`${name}: malformed or duplicate checksum record.`);
      records.set(match[2], match[1]);
    }
    for (const [file, digest] of records) {
      requireMatch(digest, sha256(join(directory, file)), `${name} / ${file} bytes`);
    }
    return records;
  }
  const manifest = JSON.parse(readText(join(directory, "DISTRIBUTION-MANIFEST.json")));
  requireMatch("mcpval.distribution-manifest", manifest.documentType, "manifest documentType");
  requireMatch("1.0.0", manifest.documentVersion, "manifest documentVersion");
  requireMatch(version, manifest.version, "manifest version");
  requireMatch(revision, manifest.sourceRevision, "manifest sourceRevision");
  requireMatch(version.includes("-") ? "preview" : "stable", manifest.channel, "manifest channel");
  const channels = manifest.channels;
  requireMatch("SHA256SUMS.txt", channels?.releaseAssets?.checksumsFile, "release checksumsFile");
  requireMatch(channels.releaseAssets.checksumsSha256, sha256(join(directory, "SHA256SUMS.txt")), "release checksums digest");
  const release = checksums("SHA256SUMS.txt");
  requireMatch("sbom-release-binaries.spdx.json", channels?.releaseSbom?.file, "release SBOM file");
  requireMatch(channels.releaseSbom.sha256, sha256(join(directory, channels.releaseSbom.file)), "release SBOM digest");
  requireMatch(`ghcr.io/${repository.toLowerCase()}`, channels?.container?.image, "container image");
  if (!/^sha256:[a-f0-9]{64}$/.test(channels?.container?.digest)) throw new Error("Missing or malformed container digest.");

  const files = [];
  for (const [channel, packageName, file] of [
    ["nuget", "McpVal", `McpVal.${version}.nupkg`],
    ["npm", "mcpval-localmcp", `mcpval-localmcp-${version}.tgz`],
  ]) {
    const record = channels[channel];
    requireMatch(packageName, record?.package, `${channel} package`);
    const subject = record?.releaseArtifact;
    requireMatch(file, subject?.file, `${channel}.releaseArtifact.file`);
    requireMatch("github-release", subject?.source, `${channel}.releaseArtifact.source`);
    requireMatch(channel === "nuget" ? "pre-publication" : "registry-identical", subject?.representation, `${channel}.releaseArtifact.representation`);
    requireMatch(`https://github.com/${repository}/releases/download/v${version}/${file}`, subject?.url, `${channel}.releaseArtifact.url`);
    const checksumFile = `mcpval.${channel}.SHA256SUMS.txt`;
    requireMatch(checksumFile, subject?.checksumsFile, `${channel}.releaseArtifact.checksumsFile`);
    requireMatch(sha256(join(directory, checksumFile)), release.get(checksumFile), `SHA256SUMS.txt / ${checksumFile}`);
    const digest = sha256(join(directory, file));
    requireMatch(digest, release.get(file), `SHA256SUMS.txt / ${file}`);
    requireMatch(digest, checksums(checksumFile).get(file), `${checksumFile} / ${file}`);
    requireMatch(digest, subject?.sha256, `${channel}.releaseArtifact.sha256`);
    if (channel === "npm") requireMatch(digest, record.sha256, "npm registry / release digest");
    files.push(join(directory, file));
  }

  const registry = channels.nuget.registryArtifact;
  requireMatch("nuget.org", registry?.source, "nuget.registryArtifact.source");
  requireMatch("repository-signed", registry?.representation, "nuget.registryArtifact.representation");
  requireMatch(`https://api.nuget.org/v3-flatcontainer/mcpval/${version.toLowerCase()}/mcpval.${version.toLowerCase()}.nupkg`,
    registry?.url, "nuget.registryArtifact.url");
  const registryDigest = sha256(registryPackage);
  requireMatch(registryDigest, registry?.sha256, "nuget.registryArtifact.sha256 / registry bytes");
  requireMatch(registryDigest, channels.nuget.sha256, "nuget.sha256 / registry bytes");
  return files;
}

export function verifyDistributionSignatures(options, files, run = spawnSync, evidence = createEvidenceReader()) {
  const { directory, registryPackage, repository, revision } = options;
  const identity = `https://github.com/${repository}/.github/workflows/ci.yml@refs/heads/main`;
  const issuer = "https://token.actions.githubusercontent.com";
  // Keep evidence private: rechecks detect mutation but cannot lock paths through subsequent installation.
  const subjects = [join(directory, "DISTRIBUTION-MANIFEST.json"), ...files];
  evidence.assertUnchanged();
  for (const file of [...subjects, registryPackage]) evidence.sha256(file);
  for (const file of subjects) evidence.readText(`${file}.sigstore.json`);
  function execute(command, args) {
    evidence.assertUnchanged();
    const result = run(command, args, { stdio: "inherit", timeout: 120000 });
    if (result.error || result.status !== 0) throw new Error(`${command} verification failed or unavailable.`);
    evidence.assertUnchanged();
  }
  for (const file of subjects) {
    execute("cosign", ["verify-blob", file, "--bundle", `${file}.sigstore.json`,
      "--certificate-identity", identity, "--certificate-oidc-issuer", issuer]);
  }
  for (const file of [...files, registryPackage]) {
    execute("gh", ["attestation", "verify", file, "--repo", repository,
      "--cert-identity", identity, "--cert-oidc-issuer", issuer,
      "--source-digest", revision, "--source-ref", "refs/heads/main"]);
  }
  execute("dotnet", ["nuget", "verify", registryPackage, "--all"]);
  evidence.assertUnchanged(true);
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    const [directory, registryPackage, version, revision, repository, mode, ...extra] = process.argv.slice(2);
    if (!repository || extra.length || (mode && mode !== "--records-only")) {
      throw new Error("Usage: node scripts/verify-distribution-manifest.mjs RELEASE_DIRECTORY REGISTRY_NUPKG VERSION SOURCE_COMMIT OWNER/REPO [--records-only]");
    }
    const options = { directory, registryPackage, version, revision, repository };
    const evidence = createEvidenceReader();
    const files = verifyDistributionRecords(options, evidence);
    if (!mode) verifyDistributionSignatures(options, files, spawnSync, evidence);
    console.log(mode ? "Distribution records agree; signatures NOT verified (not installation admission)." :
      "Distribution package records, signatures and provenance verified; container runtime verification remains separate.");
  } catch (error) {
    console.error(`Distribution verification failed: ${error.message}`);
    process.exitCode = 1;
  }
}
