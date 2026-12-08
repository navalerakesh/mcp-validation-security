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
  return expression.replace(/^\$\{\{\s*|\s*\}\}$/g, "").trim().split(/\s*&&\s*/).every(term => {
    if (term === "!cancelled()") return !context.cancelled;
    const status = /^!contains\(needs\.\*\.result, '(failure|cancelled|skipped)'\)$/.exec(term);
    // Job-level wildcards include indirect needs, unlike the runner's step context.
    if (status) return !Object.values(context.needs).includes(status[1]);
    const prerequisite = /^needs\.([\w-]+)\.result == 'success'$/.exec(term);
    if (prerequisite) return context.needs[prerequisite[1]] === "success";
    const match = /^(github\.ref|needs\.build-and-test\.outputs\.publish) == ('[^']*')$/.exec(term);
    assert.ok(match, `Unreviewed release-admission expression: ${term}`);
    const expected = match[2].slice(1, -1);
    return context[match[1]] === expected;
  });
}

function prerequisiteResults(job, visited = {}) {
  const needs = workflow.jobs[job].needs;
  for (const dependency of Array.isArray(needs) ? needs : needs ? [needs] : []) {
    if (Object.hasOwn(visited, dependency)) continue;
    visited[dependency] = dependency === "mutation" ? "skipped" : "success";
    prerequisiteResults(dependency, visited);
  }
  return visited;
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

test("mutation qualifies only PRs, not main pushes or manual runs", () => {
  const build = workflow.jobs["build-and-test"];
  assert.ok(!build.steps.some(step => step.run === "scripts/validate-mutation.sh"));
  const mutationJob = workflow.jobs.mutation;
  const mutation = Object.values(workflow.jobs).flatMap(job => job.steps ?? [])
    .filter(step => step.run === "scripts/validate-mutation.sh");
  assert.equal(mutation.length, 1, "Keep one authoritative mutation gate");
  assert.equal(mutation[0].id, "mutation");
  assert.equal(mutationJob.if, "github.event_name == 'pull_request'",
    "Default success() must prevent mutation after any failed/skipped prerequisite");
  assert.ok(!mutation[0]["continue-on-error"], "Mutation failures must fail the required Build & Test job");
  assert.ok(!mutationJob["continue-on-error"]);
  assert.ok(!build["continue-on-error"]);
  const upload = mutationJob.steps.find(step => step.with?.name === "mutation-evidence");
  assert.equal(upload.if, "${{ always() && steps.mutation.outcome != 'skipped' }}",
    "Keep failure evidence without requesting nonexistent evidence when mutation is skipped");
});

test("expensive mutation follows package and smoke qualification, with one stable final required check", () => {
  for (const prerequisite of ["build-and-test", "windows-supervision", "security-analysis", "package",
    "standalone-artifact-smoke", "docker-package", "package-install-smoke", "nuget-package", "npm-package"]) {
    assert.ok(workflow.jobs.mutation.needs.includes(prerequisite), `Mutation must wait for ${prerequisite}`);
    assert.ok(workflow.jobs.qualification.needs.includes(prerequisite), `Required check must include ${prerequisite}`);
    assert.ok(!dependsOn(prerequisite, "mutation"), `${prerequisite} must not wait for mutation`);
  }
  assert.deepEqual(Object.entries(workflow.jobs).filter(([, job]) => job.name === "Build & Test")
    .map(([id]) => id), ["qualification"]);
  assert.ok(workflow.jobs.qualification.needs.includes("mutation"));
  assert.ok(workflow.jobs["release-reservation"].needs.includes("qualification"));
  assert.equal(workflow.jobs.qualification.if, "${{ !cancelled() }}");
  assert.ok(!workflow.jobs.qualification["continue-on-error"]);
  const standalone = workflow.jobs["standalone-artifact-smoke"].steps.find(step =>
    step.name === "Qualify saved recovery against uploaded standalone").run;
  assert.ok(standalone.includes("npm ci --ignore-scripts"));
  assert.ok(standalone.indexOf("npm run build") > standalone.indexOf("npm ci --ignore-scripts"));
  assert.ok(standalone.indexOf("npm run build") < standalone.indexOf("node --import tsx --test"),
    "A clean checkout must build the wrapper before the nested-wrapper standalone test.");
});

for (const [event, ref] of [
  ["pull_request", "refs/pull/111/merge"], ["push", "refs/heads/main"],
  ["workflow_dispatch", "refs/heads/main"], ["workflow_dispatch", "refs/heads/feature"],
]) {
  test(`final required check enforces every event-applicable prerequisite: ${event}/${ref}`, () => {
    const gate = workflow.jobs.qualification;
    const step = gate.steps.find(item => item.name === "Require complete qualification");
    assert.equal(step.env.QUALIFICATION_RESULTS, "${{ toJson(needs) }}");
    assert.equal(step.env.QUALIFICATION_EVENT, "${{ github.event_name }}");
    assert.equal(step.env.QUALIFICATION_REF, "${{ github.ref }}");
    const results = Object.fromEntries(gate.needs.map(job => [job, { result:
      (job === "mutation" && event !== "pull_request") ||
      (job === "report-quality" && (event === "pull_request" || ref !== "refs/heads/main"))
        ? "skipped" : "success" }]));
    const check = value => spawnSync("bash", ["-c", step.run], { encoding: "utf8", env: {
      ...process.env, QUALIFICATION_RESULTS: JSON.stringify(value), QUALIFICATION_EVENT: event, QUALIFICATION_REF: ref,
    } });
    const success = check(results);
    assert.equal(success.status, 0, success.stderr);
    assert.notEqual(check({}).status, 0, "Absent evidence cannot pass");
    for (const [job, evidence] of Object.entries(results)) {
      for (const outcome of ["failure", "cancelled", "skipped"]) {
        if (outcome === evidence.result) continue;
        const rejected = check({ ...results, [job]: { result: outcome } });
        assert.notEqual(rejected.status, 0, `${job}/${outcome} must block qualification`);
        assert.ok(rejected.stderr.includes(job), "Name the failed prerequisite");
      }
    }
  });
}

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
    const context = { "github.ref": ref, "needs.build-and-test.outputs.publish": String(expected),
      cancelled: false };
    for (const name of publicationJobs)
      assert.equal(admitted(workflow.jobs[name].if, { ...context, needs: prerequisiteResults(name) }), expected, name);
  });

}

test("publication guards admit main with skipped mutation ancestors but reject every unsuccessful direct prerequisite", () => {
    for (const name of publicationJobs) {
      const job = workflow.jobs[name];
      assert.ok(job.if.includes("!cancelled()"),
        `${name} needs an explicit status function because mutation is a skipped ancestor on main`);
      const context = { "github.ref": "refs/heads/main", "needs.build-and-test.outputs.publish": "true",
        cancelled: false, needs: prerequisiteResults(name) };
      assert.equal(context.needs.mutation, "skipped", `${name} must exercise the real main-run ancestor state`);
      assert.equal(admitted(job.if, context), true, `${name} must allow qualified main publication`);
      assert.equal(admitted(job.if, { ...context, cancelled: true }), false, name);
      for (const prerequisite of job.needs) {
        for (const result of ["failure", "cancelled", "skipped", "", undefined]) {
          const needs = { ...context.needs, [prerequisite]: result };
          assert.equal(admitted(job.if, { ...context, needs }), false, `${name}/${prerequisite}/${result}`);
        }
      }
    }
});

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
