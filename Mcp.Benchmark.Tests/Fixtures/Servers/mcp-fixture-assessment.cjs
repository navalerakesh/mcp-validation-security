#!/usr/bin/env node
const { readFileSync, writeFileSync, appendFileSync, existsSync } = require("node:fs");
const { startFixtureServer } = require("./mcp-fixture-runtime.cjs");
// A native Windows Ctrl+C targets the isolated console, not an individual PID.
// Keep the owned target alive so the CLI's bounded drain, not target termination, is measured.
if (process.platform === "win32") process.on("SIGINT", () => {});
const [statePath, auditPath, variant = "complete", credentialPath] = process.argv.slice(2);
const credential = credentialPath ? readFileSync(credentialPath, "utf8") : undefined;
if (!statePath || !auditPath) throw new Error("Owned state and audit paths required.");
const audit = entry => appendFileSync(auditPath, JSON.stringify(entry) + "\n");
audit({ lifecycle: "started" });
const pause = milliseconds => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, milliseconds);
const waitForRelease = () => {
  const deadline = Date.now() + 7000;
  while (!existsSync(auditPath + ".release") && Date.now() < deadline) pause(10);
};
let reads = 0;
startFixtureServer("modern", method => {
  audit({ method });
  if (variant === "before-dispatch" && method === "tools/list") pause(1000);
}, () => true, response => response.result?.rpcError
  ? { jsonrpc: "2.0", id: response.id, error: { code: -32603, message: "Owned error" } } : response,
profile => {
  profile.initialize.capabilities = profile.discover.capabilities = { tools: {} };
  profile.prompts = []; profile.resources = []; profile.resourceTemplates = [];
  const schema = { type: "object", properties: {
    method: { type: "string", enum: ["create", "update", "cleanup", "get"] },
    issue_number: variant === "secret-binding" ? { type: "string" } : { type: "integer", minimum: 1 },
    owner: { type: "string" }, repo: { type: "string" },
    title: { type: "string" }, value: { type: "string" }
  }, required: ["method"], additionalProperties: false };
  profile.toolsPages = [[
    { name: "issue_write", description: "Mutates an owned fixture entity.", inputSchema: schema,
      annotations: { readOnlyHint: false, destructiveHint: true, openWorldHint: false, idempotentHint: false } },
    { name: "issue_read", description: "Reads the owned fixture entity.", inputSchema: schema,
      annotations: { readOnlyHint: true, destructiveHint: false, openWorldHint: false, idempotentHint: true } }
  ]];
  if (variant === "catalog-with-binding-failure")
    profile.toolsPages[0].push({
      name: "unselected_read", description: "Discovered but not selected for this saved plan.",
      inputSchema: { type: "object", properties: {} },
      annotations: { readOnlyHint: true, destructiveHint: false }
    });
  profile.toolCall = request => {
    const args = request.params.arguments;
    const label = args.method === "get" ? `read-${++reads}` : args.method;
    audit({ call: label, issue_number: args.issue_number, owner: args.owner, repo: args.repo });
    if (args.owner !== "approved-owner" || args.repo !== "approved-repository") throw new Error("Fixture rejected changed authority.");
    if (variant === "delayed-complete") pause(2000);
    let state = existsSync(statePath) ? JSON.parse(readFileSync(statePath, "utf8")) : null;
    if (args.method === "create") {
      if (state) throw new Error("Fixture refuses duplicate create.");
      state = { id: variant === "secret-binding" ? credential : "991827364512345",
        number: 731947283601, title: args.title, value: args.value, state: "open" };
      writeFileSync(statePath, JSON.stringify(state));
      if (variant === "in-flight") waitForRelease();
      if (variant === "uncertain" || variant === "timeout") pause(7000);
    } else {
      const isParent = variant === "identity-switch" && args.issue_number === state.number + 1;
      const identity = variant === "secret-binding" ? state.id : state.number;
      if (args.issue_number !== identity && !isParent) throw new Error("Fixture rejected a database ID or unowned issue number.");
      if (args.method === "update") state.value = args.value;
      if (args.method === "cleanup") {
        if (isParent) state.parentState = "closed";
        else state.state = "closed";
      }
      if (args.method !== "get") writeFileSync(statePath, JSON.stringify(state));
    }
    if (variant === "before-cleanup" && label === "read-2") waitForRelease();
    if (variant === "rpc-error" && label === "read-2") return { rpcError: true };
    if (variant === "update-rpc-error" && label === "update") return { rpcError: true };
    let completed = variant === "failed-verification" && label === "read-2" ? { ...state, value: "unexpected" } : state;
    if (variant === "wrong-run-owner" && label === "read-1") completed = { ...state, title: "not-this-run" };
    if (args.method === "create") {
      let url = "https://example.test/approved-owner/approved-repository/issues/" + state.number;
      if (variant === "url-wrong-origin") url = url.replace("example.test", "other.test");
      if (variant === "url-wrong-prefix") url = url.replace("approved-repository", "other-repository");
      if (variant === "url-encoded") url = url.replace(String(state.number), "%37%33%31%39%34%37");
      if (variant === "url-overflow") url = url.replace(String(state.number), "9223372036854775808");
      completed = { id: state.id, url: ["invalid-binding", "catalog-with-binding-failure"].includes(variant) ? 42 : url };
      if (credential) completed.debugCredential = credential;
      if (variant === "identity-switch") completed.parentUrl = url.replace(String(state.number), String(state.number + 1));
    }
    return { content: [{ type: "text", text: variant === "malformed-text" ? "{bad" : JSON.stringify(completed) }],
      isError: variant === "application-error" && label === "read-2" };
  };
});
