import assert from "node:assert/strict";
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { spawnSync } from "node:child_process";
import test from "node:test";

const require = createRequire(new URL("../../mcpval-mcp/package.json", import.meta.url));
const { parse } = require("yaml");
const workflow = parse(readFileSync(new URL("../../.github/workflows/ci.yml", import.meta.url), "utf8"));
const publicationJobs = ["release-reservation", "publish", "package-attest", "nuget-publish", "npm-publish", "docker-publish"];
const admissionStep = workflow.jobs["build-and-test"].steps.find(step => step.id === "release-admission");

function admitted(expression, context) {
  return expression.split(" && ").every(term => {
    const match = /^(github\.ref|needs\.build-and-test\.outputs\.publish) == ('[^']*')$/.exec(term);
    assert.ok(match, `Unreviewed release-admission expression: ${term}`);
    const expected = match[2].slice(1, -1);
    return context[match[1]] === expected;
  });
}

function dependsOn(job, prerequisite, visited = new Set()) {
  if (visited.has(job)) return false;
  visited.add(job);
  const needs = workflow.jobs[job].needs;
  const dependencies = Array.isArray(needs) ? needs : needs ? [needs] : [];
  return dependencies.includes(prerequisite) ||
    dependencies.some(dependency => dependsOn(dependency, prerequisite, visited));
}

test("manual runs default to qualification without publication", () => {
  assert.equal(workflow.on.workflow_dispatch.inputs.publish.type, "boolean");
  assert.equal(workflow.on.workflow_dispatch.inputs.publish.default, false);
  assert.deepEqual(workflow.on.push.branches, ["main"]);
  assert.deepEqual(workflow.on.pull_request.branches, ["main"]);
});

test("mutation qualifies PRs and manual runs without repeating on main pushes", () => {
  const build = workflow.jobs["build-and-test"];
  const mutation = build.steps.filter(step => step.run === "scripts/validate-mutation.sh");
  assert.equal(mutation.length, 1, "Keep one authoritative mutation gate");
  assert.equal(mutation[0].id, "mutation");
  assert.equal(mutation[0].if,
    "github.event_name == 'pull_request' || github.event_name == 'workflow_dispatch'");
  assert.ok(!mutation[0]["continue-on-error"], "Mutation failures must fail the required Build & Test job");
  assert.ok(!build["continue-on-error"]);
  const upload = build.steps.find(step => step.with?.name === "mutation-evidence");
  assert.equal(upload.if, "${{ always() && steps.mutation.outcome != 'skipped' }}",
    "Keep failure evidence without requesting nonexistent evidence when mutation is skipped");
});

for (const [event, ref, publish, version, expected, invalidBefore] of [
  ["push", "refs/heads/main", "", "3.3.0", true],
  ["push", "refs/heads/main", "true", "3.2.0", false],
  ["push", "refs/heads/feature", "", "3.3.0", false],
  ["pull_request", "refs/heads/main", "true", "3.3.0", false],
  ["workflow_dispatch", "refs/heads/feature", "true", "3.3.0", false],
  ["workflow_dispatch", "refs/heads/main", "", "3.3.0", false],
  ["workflow_dispatch", "refs/heads/main", "false", "3.3.0", false],
  ["workflow_dispatch", "refs/heads/main", "true", "3.3.0", true],
  ["push", "refs/heads/main", "", "3.1.0", null],
  ["push", "refs/heads/main", "", "3.3.0", null, "0000000000000000000000000000000000000000"],
  ["push", "refs/heads/main", "", "3.3.0", null, "ffffffffffffffffffffffffffffffffffffffff"],
]) {
  test(`publication admission: ${event}/${ref}/${publish}/${version}/${invalidBefore ?? "known-base"}`, t => {
    const directory = mkdtempSync(join(tmpdir(), "mcpval-release-admission-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const git = (...args) => {
      const result = spawnSync("git", args, { cwd: directory, encoding: "utf8" });
      assert.equal(result.status, 0, result.stderr);
      return result.stdout.trim();
    };
    git("init", "--quiet");
    mkdirSync(join(directory, "hooks"));
    git("config", "core.hooksPath", join(directory, "hooks"));
    writeFileSync(join(directory, "Directory.Build.props"), "<Project><VersionPrefix>3.2.0</VersionPrefix></Project>\n");
    git("add", "Directory.Build.props");
    git("-c", "user.name=Release Test", "-c", "user.email=release@example.invalid",
      "commit", "--quiet", "--no-gpg-sign", "-m", "Fixture base");
    mkdirSync(join(directory, "scripts"));
    copyFileSync(new URL("../verify-version-promotion.mjs", import.meta.url),
      join(directory, "scripts/verify-version-promotion.mjs"));
    const output = join(directory, "output");
    writeFileSync(output, "");
    const result = spawnSync("bash", ["-c", admissionStep.run], {
      cwd: directory,
      encoding: "utf8",
      env: {
        ...process.env,
        GITHUB_REF: ref,
        GITHUB_EVENT_NAME: event,
        PUBLISH_REQUESTED: publish,
        RELEASE_VERSION: version,
        BEFORE_SHA: invalidBefore ?? git("rev-parse", "HEAD"),
        GITHUB_OUTPUT: output,
      },
    });
    const recorded = readFileSync(output, "utf8").trim();
    if (expected === null) {
      assert.notEqual(result.status, 0);
      assert.notEqual(result.stderr.trim(), "", "Invalid release admission needs a diagnostic");
      assert.equal(recorded, "", "Failed admission must not emit publication authority");
      return;
    }
    assert.equal(result.status, 0, result.stderr);
    assert.equal(recorded, `publish=${expected}`);
    const context = { "github.ref": ref, "needs.build-and-test.outputs.publish": String(expected) };
    for (const name of publicationJobs)
      assert.equal(admitted(workflow.jobs[name].if, context), expected, name);
  });
}

test("publication admission does not remove qualification or protected environments", () => {
  assert.equal(workflow.jobs["build-and-test"].outputs.publish, "${{ steps.release-admission.outputs.publish }}");
  assert.equal(admissionStep.env.BEFORE_SHA, "${{ github.event.before }}");
  assert.equal(admissionStep.env.RELEASE_VERSION, "${{ steps.version.outputs.version }}");
  assert.equal(admissionStep.env.PUBLISH_REQUESTED, "${{ inputs.publish }}");
  const prerequisites = workflow.jobs["release-reservation"].needs;
  for (const job of ["build-and-test", "windows-supervision", "security-analysis", "package", "standalone-artifact-smoke",
    "docker-package", "package-install-smoke", "nuget-package", "npm-package", "report-quality"])
    assert.ok(prerequisites.includes(job), `Missing prerequisite: ${job}`);
  assert.equal(workflow.jobs["report-quality"].if,
    "github.ref == 'refs/heads/main' && (github.event_name == 'push' || github.event_name == 'workflow_dispatch')");
  for (const name of ["package", "package-install-smoke", "nuget-package", "npm-package"])
    assert.ok(!workflow.jobs[name].if?.includes("inputs.publish"), `${name} must qualify without publication`);
  assert.equal(workflow.jobs["nuget-publish"].environment, "NuGet");
  assert.equal(workflow.jobs["npm-publish"].environment, "Npm");
  assert.equal(workflow.jobs["docker-publish"].environment, "Ghcr");
  for (const name of publicationJobs.filter(name => name !== "release-reservation"))
    assert.ok(dependsOn(name, "release-reservation"), `${name} must retain immutable release admission`);
});
