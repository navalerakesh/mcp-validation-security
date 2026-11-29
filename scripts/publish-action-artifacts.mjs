import { appendFile, mkdir, mkdtemp, realpath } from "node:fs/promises";
import { join } from "node:path";
import { inspectCommittedArtifacts as inspectActionArtifacts } from "../mcpval-mcp/src/artifact-integrity.mjs";

export { inspectActionArtifacts };

const requireValue = condition => { if (!condition) throw new Error("Invalid artifact publication arguments."); };

if (import.meta.main) {
  try {
    const [operation, directory, exit, dryRun] = process.argv.slice(2);
    requireValue(typeof directory === "string" && directory.length > 0 && !/[\r\n\u0000]/u.test(directory));
    if (operation === "prepare") {
      await mkdir(directory, { recursive: true });
      console.log(await mkdtemp(join(await realpath(directory), "mcpval-action-")));
    } else {
      requireValue(operation === "publish" && /^(0|[1-9][0-9]{0,2})$/.test(exit ?? "") && ["true", "false"].includes(dryRun));
      const result = await inspectActionArtifacts(directory, Number(exit), dryRun === "true");
      requireValue(typeof process.env.GITHUB_OUTPUT === "string" && process.env.GITHUB_OUTPUT.length > 0);
      await appendFile(process.env.GITHUB_OUTPUT, Object.entries(result.outputs).map(([key, value]) => `${key}=${value}\n`).join(""));
      if (result.exitCode !== 0) console.error("::error::Validation artifacts are missing, corrupt, or inconsistent; collector status is retained separately.");
      process.exitCode = result.exitCode;
    }
  } catch {
    console.error("::error::Unable to prepare or publish typed artifact outputs; no target or file contents are disclosed.");
    process.exitCode = 70;
  }
}
