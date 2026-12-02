#!/usr/bin/env node

const { startFixtureServer, createMethodAudit } = require("./mcp-fixture-runtime.cjs");
const { appendFileSync, closeSync } = require("node:fs");
const { isAbsolute } = require("node:path");

const auditMethod = createMethodAudit(process.argv);
const processArgument = process.argv.indexOf("--audit-processes");
const processFile = processArgument < 0 ? null : process.argv[processArgument + 1];
if (processArgument >= 0 && (!processFile || !isAbsolute(processFile))) throw new Error("Fixture process audit requires an absolute output path.");
if (processFile) appendFileSync(processFile, `${JSON.stringify({ pid: process.pid, parentPid: process.ppid })}\n`, { mode: 0o600 });
const holdArgument = process.argv.indexOf("--hold-method");
const heldMethod = holdArgument < 0 ? null : process.argv[holdArgument + 1];
if (holdArgument >= 0 && heldMethod !== "tools/list") throw new Error("Only tools/list can be held by this fixture.");
const notificationArgument = process.argv.indexOf("--notifications-before-response");
const notificationCount = notificationArgument < 0 ? 0 : Number(process.argv[notificationArgument + 1]);
if (!Number.isInteger(notificationCount) || notificationCount < 0 || notificationCount > 65) throw new Error("Invalid fixture notification count.");
const delayArgument = process.argv.indexOf("--catalog-delay-ms");
const catalogDelay = delayArgument < 0 ? 0 : Number(process.argv[delayArgument + 1]);
if (!Number.isInteger(catalogDelay) || catalogDelay < 0 || catalogDelay > 100) throw new Error("Invalid fixture catalog delay.");
startFixtureServer("compliant", method => {
	if (method === "notifications/initialized" && process.argv.includes("--close-notification-stdout")) {
		closeSync(1);
	}
	if (method === "notifications/initialized" && process.argv.includes("--partial-notification-response")) {
		process.stdout.write('{"jsonrpc":"2.0"');
	}
	auditMethod(method);
}, method => method !== heldMethod, response => {
	if (Array.isArray(response.result?.tools)) {
		if (catalogDelay) Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, catalogDelay);
		if (process.argv.includes("--catalog-rpc-error"))
			return { jsonrpc: "2.0", id: response.id, error: { code: -32601, message: "Owned catalog failure" } };
	}
	for (let index = 0; index < notificationCount; index++) {
		process.stdout.write(`${JSON.stringify({ jsonrpc: "2.0", method: "notifications/message", params: { level: "info", data: "owned fixture notification" } })}\n`);
	}
	return process.argv.includes("--mismatch-response-id") && Object.prototype.hasOwnProperty.call(response, "id")
		? { ...response, id: "unrelated-fixture-response" }
		: response;
});