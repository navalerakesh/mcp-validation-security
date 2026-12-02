import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import test from "node:test";

const require = createRequire(new URL("../../mcpval-mcp/package.json", import.meta.url));
const { parse } = require("yaml");
const workflow = parse(readFileSync(new URL("../../.github/workflows/ci.yml", import.meta.url), "utf8"));
const publicationJobs = ["release-reservation", "publish", "package-attest", "nuget-publish", "npm-publish", "docker-publish"];

function admitted(expression, context) {
  return expression.split(" && ").every(term => {
    const match = /^(github\.ref|github\.event_name|inputs\.publish) == ('[^']*'|true)$/.exec(term);
    assert.ok(match, `Unreviewed release-admission expression: ${term}`);
    const expected = match[2] === "true" ? true : match[2].slice(1, -1);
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

for (const [event, ref, publish, expected] of [
  ["push", "refs/heads/main", true, false],
  ["pull_request", "refs/heads/main", true, false],
  ["workflow_dispatch", "refs/heads/feature", true, false],
  ["workflow_dispatch", "refs/heads/main", undefined, false],
  ["workflow_dispatch", "refs/heads/main", false, false],
  ["workflow_dispatch", "refs/heads/main", true, true],
]) {
  test(`publication admission: ${event}/${ref}/${publish}`, () => {
    const context = { "github.event_name": event, "github.ref": ref, "inputs.publish": publish };
    for (const name of publicationJobs)
      assert.equal(admitted(workflow.jobs[name].if, context), expected, name);
  });
}

test("publication admission does not remove qualification or protected environments", () => {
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
