#!/usr/bin/env node

const { startFixtureServer, createMethodAudit } = require("./mcp-fixture-runtime.cjs");

startFixtureServer("modern", createMethodAudit(process.argv));