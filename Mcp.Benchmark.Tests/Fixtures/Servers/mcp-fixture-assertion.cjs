#!/usr/bin/env node

const { readFileSync, statSync } = require("node:fs");
const { isAbsolute } = require("node:path");
const { startFixtureServer, createMethodAudit } = require("./mcp-fixture-runtime.cjs");

const stateArgument = process.argv.indexOf("--state-file");
const stateFile = stateArgument < 0 ? null : process.argv[stateArgument + 1];
if (!stateFile || !isAbsolute(stateFile)) throw new Error("An absolute owned fixture state file is required.");

startFixtureServer("modern", createMethodAudit(process.argv), () => true, response =>
  response.result?.ownedRpcError
    ? { jsonrpc: "2.0", id: response.id, error: { code: -32602, message: response.result.ownedRpcError } }
    : response, profile => {
  const capabilities = { tools: {} };
  profile.initialize.capabilities = capabilities;
  profile.discover.capabilities = capabilities;
  profile.toolsPages = [[{
    name: "get_counter",
    title: "Read owned counter",
    description: "Reads the scalar value of the owned assertion fixture without changing it.",
    annotations: { readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false },
    inputSchema: { type: "object", properties: {}, additionalProperties: false }
  }]];
  profile.prompts = [];
  profile.resources = [];
  profile.resourceTemplates = [];
  profile.toolCall = () => {
    if (statSync(stateFile).size > 4096) throw new Error("Owned fixture state exceeds its limit.");
    const state = JSON.parse(readFileSync(stateFile, "utf8"));
    if (state.mode === "rpc-error") return { ownedRpcError: state.value };
    if (state.mode === "input-required")
      return { resultType: "input_required", requestState: "owned-state", inputRequests: { input: { method: "roots/list" } } };
    if (state.mode !== "complete") throw new Error("Unsupported owned fixture state.");
    return {
      content: [{ type: "text", text: "Owned counter response." }],
      structuredContent: Object.hasOwn(state, "value") ? { value: state.value } : {},
      isError: false
    };
  };
});
