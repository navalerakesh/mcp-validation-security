import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { closeSync, ftruncateSync, mkdirSync, mkdtempSync, openSync, readFileSync, renameSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { spawnSync } from "node:child_process";
import { join, resolve } from "node:path";
import test from "node:test";
import { createEvidenceReader, verifyDistributionRecords, verifyDistributionSignatures } from "../verify-distribution-manifest.mjs";

function fixture(t) {
  const root = mkdtempSync(resolve(".distribution-evidence-test-"));
  const directory = join(root, "release-assets");
  mkdirSync(directory);
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const digest = value => createHash("sha256").update(value).digest("hex");
  const write = (file, value) => { writeFileSync(join(directory, file), value); return digest(value); };
  const version = "3.3.0";
  const revision = "a".repeat(40);
  const repository = "owner/repository";
  const channels = {};
  const sums = [];
  for (const [channel, packageName, file, representation] of [
    ["nuget", "McpVal", "McpVal.3.3.0.nupkg", "pre-publication"],
    ["npm", "mcpval-localmcp", "mcpval-localmcp-3.3.0.tgz", "registry-identical"],
  ]) {
    const sha256 = write(file, `${channel} release bytes`);
    write(`${file}.sigstore.json`, "{}");
    const checksumsFile = `mcpval.${channel}.SHA256SUMS.txt`;
    const checksumsDigest = write(checksumsFile, `${sha256}  ${file}\n`);
    sums.push(`${sha256}  ${file}`, `${checksumsDigest}  ${checksumsFile}`);
    channels[channel] = { package: packageName, sha256, releaseArtifact: {
      source: "github-release", representation, file, checksumsFile, sha256,
      url: `https://github.com/${repository}/releases/download/v${version}/${file}`,
    } };
  }
  mkdirSync(join(directory, "registry"));
  const registryPackage = join(directory, "registry/package.nupkg");
  channels.nuget.sha256 = write("registry/package.nupkg", "repository-signed bytes");
  channels.nuget.registryArtifact = {
    source: "nuget.org", representation: "repository-signed", sha256: channels.nuget.sha256,
    url: `https://api.nuget.org/v3-flatcontainer/mcpval/${version}/mcpval.${version}.nupkg`,
  };
  channels.releaseAssets = { checksumsFile: "SHA256SUMS.txt", checksumsSha256: write("SHA256SUMS.txt", `${sums.join("\n")}\n`) };
  channels.releaseSbom = { file: "sbom-release-binaries.spdx.json", sha256: write("sbom-release-binaries.spdx.json", "{}") };
  channels.container = { image: `ghcr.io/${repository}`, digest: `sha256:${"b".repeat(64)}` };
  const manifest = { documentType: "mcpval.distribution-manifest", documentVersion: "1.0.0",
    version, sourceRevision: revision, channel: "stable", channels };
  const save = () => write("DISTRIBUTION-MANIFEST.json", JSON.stringify(manifest));
  save();
  write("DISTRIBUTION-MANIFEST.json.sigstore.json", "{}");
  return { root, options: { directory, registryPackage, version, revision, repository }, manifest, save, write };
}

test("distinct pre-publication and repository-signed NuGet bytes are valid subjects", t => {
  const { options } = fixture(t);
  assert.equal(verifyDistributionRecords(options).length, 2);
});

for (const [name, change, diagnostic] of [
  ["conflicting legacy registry digest", f => { f.manifest.channels.nuget.sha256 = f.manifest.channels.nuget.releaseArtifact.sha256; }, /nuget.sha256/],
  ["conflicting explicit registry digest", f => { f.manifest.channels.nuget.registryArtifact.sha256 = "c".repeat(64); }, /registryArtifact.sha256/],
  ["missing subject", f => { delete f.manifest.channels.nuget.releaseArtifact; }, /releaseArtifact.file/],
  ["missing registry subject", f => { delete f.manifest.channels.nuget.registryArtifact; }, /registryArtifact.source/],
  ["missing registry digest", f => { delete f.manifest.channels.nuget.sha256; }, /nuget.sha256/],
  ["missing release checksum digest", f => { delete f.manifest.channels.releaseAssets.checksumsSha256; }, /release checksums digest/],
  ["wrong source", f => { f.manifest.channels.nuget.registryArtifact.url = "https://example.invalid/package"; }, /registryArtifact.url/],
  ["wrong representation", f => { f.manifest.channels.nuget.releaseArtifact.representation = "repository-signed"; }, /representation/],
  ["historical manifest without explicit subjects", f => {
    delete f.manifest.channels.nuget.releaseArtifact;
    delete f.manifest.channels.nuget.registryArtifact;
    delete f.manifest.channels.npm.releaseArtifact;
  }, /releaseArtifact.file/],
  ["unsupported manifest version", f => { f.manifest.documentVersion = "2.0.0"; }, /documentVersion/],
  ["missing channel checksum", f => { rmSync(join(f.options.directory, "mcpval.nuget.SHA256SUMS.txt")); }, /ENOENT/],
  ["missing signed archive", f => { rmSync(f.options.registryPackage); }, /ENOENT/],
  ["changed release bytes", f => { f.write("McpVal.3.3.0.nupkg", "changed"); }, /bytes/],
  ["wrong expected version", f => { f.options.version = "3.3.1"; }, /manifest version/],
  ["wrong expected source commit", f => { f.options.revision = "c".repeat(40); }, /sourceRevision/],
  ["conflicting npm digest", f => { f.manifest.channels.npm.sha256 = "c".repeat(64); }, /npm registry/],
  ["conflicting release subject digest", f => { f.manifest.channels.nuget.releaseArtifact.sha256 = "c".repeat(64); }, /releaseArtifact.sha256/],
  ["malformed container digest", f => { f.manifest.channels.container.digest = "unknown"; }, /container digest/],
  ["missing checksum entry", f => {
    f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt",
      `${f.manifest.channels.npm.sha256}  mcpval-localmcp-3.3.0.tgz\n`);
  }, /SHA256SUMS.txt \/ mcpval.nuget/],
  ["duplicate checksum", f => {
    const line = `${f.manifest.channels.nuget.releaseArtifact.sha256}  McpVal.3.3.0.nupkg\n`;
    f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt", line + line);
  }, /duplicate/],
  ["path traversal checksum", f => {
    f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt", `${"a".repeat(64)}  ../package\n`);
  }, /malformed/],
]) {
  test(`rejects ${name}`, t => {
    const f = fixture(t);
    change(f);
    f.save();
    assert.throws(() => verifyDistributionRecords(f.options), diagnostic);
  });
}

test("malformed manifest is unavailable evidence rather than a successful record", t => {
  const f = fixture(t);
  f.write("DISTRIBUTION-MANIFEST.json", "{");
  assert.throws(() => verifyDistributionRecords(f.options), SyntaxError);
});

for (const file of ["DISTRIBUTION-MANIFEST.json", "SHA256SUMS.txt", "McpVal.3.3.0.nupkg", "registry/package.nupkg"]) {
  test(`rejects symlink evidence: ${file}`, t => {
    const f = fixture(t);
    const path = join(f.options.directory, file);
    const target = join(f.root, "outside-release");
    writeFileSync(target, readFileSync(path));
    rmSync(path);
    symlinkSync(target, path);
    assert.throws(() => verifyDistributionRecords(f.options), /without symlinks/);
  });
}

test("rejects a symlinked evidence directory even when its files are regular", t => {
  const f = fixture(t);
  const directory = join(f.root, "linked-release");
  symlinkSync(f.options.directory, directory, "dir");
  assert.throws(() => verifyDistributionRecords({ ...f.options, directory }), /without symlinks/);
});

test("rejects directories in place of package files", t => {
  const f = fixture(t);
  const path = join(f.options.directory, "McpVal.3.3.0.nupkg");
  rmSync(path);
  mkdirSync(path);
  assert.throws(() => verifyDistributionRecords(f.options), /regular files/);
});

for (const path of ["/package", "nested/package", "nested\\package", ".."]) {
  test(`rejects non-basename checksum path: ${path}`, t => {
    const f = fixture(t);
    f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt", `${"a".repeat(64)}  ${path}\n`);
    f.save();
    assert.throws(() => verifyDistributionRecords(f.options), /malformed/);
  });
}

test("rejects excessive checksum entries before opening their referenced files", t => {
  const f = fixture(t);
  const lines = Array.from({ length: 65 }, (_, index) => `${"a".repeat(64)}  absent-${index}\n`).join("");
  f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt", lines);
  f.save();
  assert.throws(() => verifyDistributionRecords(f.options), /checksum entry count/);
});

for (const extraNugetEntries of [44, 45]) {
  test(`aggregate checksum entries ${extraNugetEntries === 44 ? "at" : "above"} budget`, t => {
    const f = fixture(t);
    const extra = Array.from({ length: 46 }, (_, i) => `${f.write(`extra-${i}`, "")}  extra-${i}`);
    const nugetFile = "mcpval.nuget.SHA256SUMS.txt";
    const nuget = readFileSync(join(f.options.directory, nugetFile), "utf8") +
      extra.slice(0, extraNugetEntries).join("\n") + "\n";
    const nugetDigest = f.write(nugetFile, nuget);
    const global = readFileSync(join(f.options.directory, "SHA256SUMS.txt"), "utf8")
      .replace(/^[a-f0-9]{64}(  mcpval.nuget.SHA256SUMS.txt)$/m, `${nugetDigest}$1`) +
      extra.join("\n") + "\n";
    f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt", global);
    f.save();
    if (extraNugetEntries === 44) assert.equal(verifyDistributionRecords(f.options).length, 2);
    else assert.throws(() => verifyDistributionRecords(f.options), /checksum entry count/);
  });
}

test("reader bounds aggregate bytes and file count without charging duplicate references", t => {
  const f = fixture(t);
  const files = ["first", "second", "third"].map(name => join(f.options.directory, name));
  files.forEach(path => writeFileSync(path, "12345678"));
  const bytes = createEvidenceReader({ maxFileBytes: 8, maxTotalBytes: 16 });
  bytes.sha256(files[0]);
  bytes.sha256(files[0]);
  bytes.sha256(files[1]);
  assert.throws(() => bytes.sha256(files[2]), /aggregate byte budget/);
  const count = createEvidenceReader({ maxFiles: 2 });
  count.sha256(files[0]);
  count.sha256(files[0]);
  count.sha256(files[1]);
  assert.throws(() => count.sha256(files[2]), /file-count budget/);
});

test("streams multi-chunk files and rejects changed cached evidence", t => {
  const f = fixture(t);
  const path = join(f.options.directory, "large");
  const content = Buffer.alloc(1024 * 1024 + 123, 42);
  writeFileSync(path, content);
  const reader = createEvidenceReader();
  assert.equal(reader.sha256(path), createHash("sha256").update(content).digest("hex"));
  assert.throws(() => reader.readText(path), /Oversized/);
  writeFileSync(path, "changed");
  assert.throws(() => reader.sha256(path), /changed during verification/);
});

test("rejects oversized package files before reading sparse payloads", t => {
  const f = fixture(t);
  const path = join(f.options.directory, "McpVal.3.3.0.nupkg");
  const fd = openSync(path, "w");
  try { ftruncateSync(fd, 128 * 1024 * 1024 + 1); } finally { closeSync(fd); }
  assert.throws(() => verifyDistributionRecords(f.options), /Oversized/);
});

test("rejects oversized checksum metadata before hashing it as an artifact", t => {
  const f = fixture(t);
  f.manifest.channels.releaseAssets.checksumsSha256 = f.write("SHA256SUMS.txt", Buffer.alloc(1024 * 1024 + 1));
  f.save();
  assert.throws(() => verifyDistributionRecords(f.options), /Oversized/);
});

test("does not pass symlinked Sigstore bundles to external verifiers", t => {
  const f = fixture(t);
  const files = verifyDistributionRecords(f.options);
  const bundle = join(f.options.directory, "DISTRIBUTION-MANIFEST.json.sigstore.json");
  rmSync(bundle);
  symlinkSync(join(f.options.directory, "DISTRIBUTION-MANIFEST.json"), bundle);
  let calls = 0;
  assert.throws(() => verifyDistributionSignatures(f.options, files, () => {
    calls++;
    return { status: 0 };
  }), /without symlinks/);
  assert.equal(calls, 0);
});

test("signature verification binds exact workflow identity, issuer, bytes and source commit", t => {
  const { options } = fixture(t);
  const files = verifyDistributionRecords(options);
  const calls = [];
  verifyDistributionSignatures(options, files, (command, args) => {
    calls.push({ command, args });
    return { status: 0 };
  });
  assert.equal(calls.length, 7);
  for (const { command, args } of calls.filter(call => call.command !== "dotnet")) {
    const identityFlag = command === "cosign" ? "--certificate-identity" : "--cert-identity";
    const issuerFlag = command === "cosign" ? "--certificate-oidc-issuer" : "--cert-oidc-issuer";
    assert.equal(args[args.indexOf(identityFlag) + 1], "https://github.com/owner/repository/.github/workflows/ci.yml@refs/heads/main");
    assert.equal(args[args.indexOf(issuerFlag) + 1], "https://token.actions.githubusercontent.com");
    if (command === "gh") assert.equal(args[args.indexOf("--source-digest") + 1], options.revision);
  }
  assert.ok(calls.some(call => call.command === "gh" && call.args.includes(options.registryPackage)));
  assert.deepEqual(calls.at(-1), { command: "dotnet", args: ["nuget", "verify", options.registryPackage, "--all"] });
});

for (const file of ["DISTRIBUTION-MANIFEST.json", "McpVal.3.3.0.nupkg", "registry/package.nupkg", "SHA256SUMS.txt"]) {
  test(`rejects ${file} swapped during successful cryptographic subprocesses`, t => {
    const f = fixture(t);
    const evidence = createEvidenceReader();
    const files = verifyDistributionRecords(f.options, evidence);
    let calls = 0;
    assert.throws(() => verifyDistributionSignatures(f.options, files, command => {
      calls++;
      if (command === "dotnet") {
        const path = join(f.options.directory, file);
        const replacement = `${path}.replacement`;
        writeFileSync(replacement, Buffer.concat([readFileSync(path), Buffer.from(" ")]));
        renameSync(replacement, path);
      }
      return { status: 0 };
    }, evidence), /changed during verification/);
    assert.equal(calls, 7, "All crypto mocks succeeded; evidence mutation must still reject admission");
  });
}

test("retains original record identities across the records-to-signatures boundary", t => {
  const f = fixture(t);
  const evidence = createEvidenceReader();
  const files = verifyDistributionRecords(f.options, evidence);
  const manifest = join(f.options.directory, "DISTRIBUTION-MANIFEST.json");
  writeFileSync(`${manifest}.replacement`, readFileSync(manifest));
  renameSync(`${manifest}.replacement`, manifest);
  let calls = 0;
  assert.throws(() => verifyDistributionSignatures(f.options, files, () => {
    calls++;
    return { status: 0 };
  }, evidence), /changed during verification/);
  assert.equal(calls, 0, "Changed record identity must reject before any subprocess");
});

test("checks snapshots even when signature verification is used without the records phase", t => {
  const f = fixture(t);
  const files = [join(f.options.directory, "McpVal.3.3.0.nupkg"), join(f.options.directory, "mcpval-localmcp-3.3.0.tgz")];
  let calls = 0;
  assert.throws(() => verifyDistributionSignatures(f.options, files, () => {
    calls++;
    f.write("DISTRIBUTION-MANIFEST.json", "{}");
    return { status: 0 };
  }), /changed during verification/);
  assert.equal(calls, 1);
});

for (const command of ["cosign", "gh", "dotnet"]) {
  test(`fails closed on unavailable or rejected ${command} evidence`, t => {
    const { options } = fixture(t);
    const files = verifyDistributionRecords(options);
    for (const result of [{ status: 1 }, { status: null, error: new Error("unavailable") }]) {
      assert.throws(() => verifyDistributionSignatures(options, files, tool =>
        tool === command ? result : { status: 0 }), new RegExp(`${command} verification failed`));
    }
  });
}

test("workflow-generated manifest verifies and gates publication in subject order", t => {
  const require = createRequire(new URL("../../mcpval-mcp/package.json", import.meta.url));
  const { parse } = require("yaml");
  const workflow = parse(readFileSync(new URL("../../.github/workflows/ci.yml", import.meta.url), "utf8"));
  const steps = workflow.jobs.publish.steps;
  const generation = steps.find(step => step.name === "Generate Cross-Channel Distribution Manifest");
  const f = fixture(t);
  const { version, revision, repository, directory, registryPackage } = f.options;
  const result = spawnSync("bash", ["-e", "-o", "pipefail", "-c",
    generation.run.replaceAll("${{ github.repository }}", repository)], {
    cwd: f.root, encoding: "utf8", env: {
      ...process.env, RELEASE_VERSION: version, RELEASE_CHANNEL: "stable",
      GITHUB_SHA: revision, GITHUB_REPOSITORY: repository,
      NUGET_SHA256: f.manifest.channels.nuget.sha256,
      NPM_SHA256: f.manifest.channels.npm.sha256,
      CONTAINER_DIGEST: f.manifest.channels.container.digest,
    },
  });
  assert.equal(result.status, 0, result.stderr);
  assert.equal(verifyDistributionRecords(f.options).length, 2);
  const order = [
    "Generate Cross-Channel Distribution Manifest", "Verify Distribution Subject Records",
    "Sign Release Assets", "Verify Distribution Signatures Before Publication", "Create Release",
  ].map(name => steps.findIndex(step => step.name === name));
  assert.ok(order.every((index, i) => index >= 0 && (!i || index > order[i - 1])));
  const download = steps.find(step => step.name === "Download Repository-Signed NuGet Evidence");
  const upload = workflow.jobs["nuget-publish"].steps.find(step => step.name === "Retain Repository-Signed NuGet Evidence");
  assert.equal(upload.with.name, download.with.name);
  assert.ok(!upload.with.name.startsWith("mcpval-"), "Registry evidence must not overwrite pre-publication release assets");
  assert.notEqual(download.with.path, "release-assets");

  const cli = spawnSync(process.execPath, [
    resolve("scripts/verify-distribution-manifest.mjs"), directory, registryPackage,
    version, revision, repository, "--records-only",
  ], { encoding: "utf8" });
  assert.equal(cli.status, 0, cli.stderr);
  assert.match(cli.stdout, /signatures NOT verified/);
  f.write("McpVal.3.3.0.nupkg", "conflicting bytes");
  const rejected = spawnSync(process.execPath, [
    resolve("scripts/verify-distribution-manifest.mjs"), directory, registryPackage,
    version, revision, repository, "--records-only",
  ], { encoding: "utf8" });
  assert.equal(rejected.status, 1);
  assert.match(rejected.stderr, /McpVal.3.3.0.nupkg bytes/);
});
